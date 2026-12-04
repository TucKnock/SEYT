using Sandbox.Game.Entities.Character;
using Sandbox.Game.Entities.Character.Components;
using Sandbox.Game.World;
using VRage.Game;
using VRage.Game.Entity;
using VRageMath;
using VRageRender.Animations;

namespace ELD.LcdYouTube
{
    internal sealed class LcdRemoteGrip : MyCharacterComponent
    {
        MyCharacterBone posedCollar;
        Vector3 animatedCollarOffset, posedCollarOffset;
        uint firstPersonRenderId = uint.MaxValue;
        // Measured camera-local difference between the native IK goal and the held,
        // cuff-connected remote on the authored idle pose (metres).
        static readonly Vector3 GripFraming = new Vector3(-.0091f, -.0013f, .0844f);

        static readonly MyDefinitionId Remote = new MyDefinitionId(typeof(MyObjectBuilder_HandToolBase), "ELD_LcdRemote");
        static readonly FingerPose[] Fingers =
        {
            new FingerPose("SE_RigR_Thumb_1", 0.136828139f, 0.263550341f, 0.0119931959f, 0.954816997f),
            new FingerPose("SE_RigR_Thumb_2", 0.0621937402f, 0.0179776698f, 0.19862175f, 0.977935672f),
            new FingerPose("SE_RigR_Thumb_3", -0.00109017757f, -0.0526869334f, 0.393244177f, 0.917922676f),
            new FingerPose("SE_RigR_Index_1", 0.0249028206f, -0.0364454687f, 0.0835609064f, 0.995524585f),
            new FingerPose("SE_RigR_Index_2", -0.00475893077f, -0.0189265646f, 0.215396494f, 0.976331651f),
            new FingerPose("SE_RigR_Index_3", -2.03918034e-06f, -1.6854658e-06f, 0.317174524f, 0.948367178f),
            new FingerPose("SE_RigR_Middle_1", 0.00213267561f, -0.00755796442f, 0.271443546f, 0.962422371f),
            new FingerPose("SE_RigR_Middle_2", 0.0261645615f, -0.0174623765f, 0.384398937f, 0.922631025f),
            new FingerPose("SE_RigR_Middle_3", -0.00479538646f, 0.00388453039f, 0.10454303f, 0.994501233f),
            new FingerPose("SE_RigR_Ring_1", -0.0137544982f, 0.0206594858f, 0.399239987f, 0.916510522f),
            new FingerPose("SE_RigR_Ring_2", -0.0158451889f, -0.00731804874f, 0.419259459f, 0.907698691f),
            new FingerPose("SE_RigR_Ring_3", -4.33510223e-07f, 6.12307815e-07f, 0.361492455f, 0.932375073f),
            new FingerPose("SE_RigR_Little_1", 0.03617296f, -0.0196070578f, 0.493311465f, 0.868879139f),
            new FingerPose("SE_RigR_Little_2", -0.0253934506f, 0.0185675975f, 0.344608903f, 0.93821913f),
            new FingerPose("SE_RigR_Little_3", -0.0270307027f, 0.0160921235f, 0.431510925f, 0.901559055f),
        };

        internal static void UpdateAttachment(ref LcdRemoteGrip grip, MyCharacter character)
        {
            if (!CanApply(character)) character = null;
            if (character != null && grip?.Entity == character) return;
            if (grip?.Entity is MyCharacter previous) previous.Components.Remove(grip);
            grip = null;
            if (character == null) return;

            grip = new LcdRemoteGrip();
            character.Components.Add(grip);
            grip.NeedsUpdateBeforeSimulation = true;
            grip.NeedsUpdateAfterSimulation = true;
        }

        public override void UpdateBeforeSimulation() => RestoreCollar();

        public override void OnBeforeRemovedFromContainer()
        {
            RestoreCollar();
            base.OnBeforeRemovedFromContainer();
        }

        void RestoreCollar()
        {
            if (posedCollar == null) return;
            if (posedCollar.Translation == posedCollarOffset) posedCollar.Translation = animatedCollarOffset;
            posedCollar.ComputeAbsoluteTransform();
            posedCollar = null;
        }

        public override void UpdateAfterSimulation()
        {
            var character = Character;
            if (!CanApply(character) || !(character.CurrentWeapon is MyEntity weapon) || weapon.Closed) return;
            var hand = character.HandItemDefinition;
            var animation = character.AnimationController;
            if (hand == null || animation.CharacterBones == null) return;
            var palm = animation.FindBone("SE_RigRPalm", out _);
            if (palm == null) return;

            if (palm.Translation != Vector3.Zero) palm.Translation = Vector3.Zero;
            if ((character.IsInFirstPersonView || character.ForceFirstPersonCamera) &&
                MySession.Static.CameraController == character)
            {
                if (character.Render.NearFlag) RegisterFirstPersonModel(weapon);
                var worldToBody = character.PositionComp.WorldMatrixNormalizedInv;
                var target = hand.RightHand * weapon.WorldMatrix * worldToBody;
                var head = character.GetHeadMatrix(true, !character.JetpackRunning, false, true, true) * worldToBody;
                FollowFirstPersonAim(palm, (Vector3)target.Translation + Vector3.TransformNormal(GripFraming, (Matrix)head));
            }
            foreach (var pose in Fingers)
            {
                var bone = animation.FindBone(pose.Bone, out _);
                if (bone != null) bone.Rotation = pose.Orientation;
            }
            animation.UpdateTransformations();

            var palmWorld = MatrixD.Normalize((MatrixD)palm.AbsoluteTransform * character.WorldMatrix);
            var corrected = MatrixD.Invert(hand.RightHand) * palmWorld;
            var current = weapon.WorldMatrix;
            if (!corrected.EqualsFast(ref current)) weapon.WorldMatrix = corrected;
        }

        void RegisterFirstPersonModel(MyEntity weapon)
        {
            var render = weapon.Render;
            if (!weapon.InScene || !render.Visible || !render.IsRenderObjectAssigned(0)) return;
            uint id = render.RenderObjectIDs[0];
            if (firstPersonRenderId == id) return;
            // An equipped tool gets a new render object while the character can already be
            // in first person. Replay the native world -> near transition once for that ID.
            render.NearFlag = false;
            render.NearFlag = true;
            firstPersonRenderId = id;
        }

        // The game's first-person IK can extend the wrist past the cuff as its torso turns.
        // Take up that distance at the shoulder girdle without changing the elbow bend,
        // forearm twist, wrist orientation, or finger contact produced by the native pose.
        void FollowFirstPersonAim(MyCharacterBone palm, Vector3 target)
        {
            var collar = palm.Parent;
            while (collar != null && collar.Name != "SE_RigRCollarbone") collar = collar.Parent;
            if (collar == null) return;
            palm.ComputeAbsoluteTransform();
            var offset = target - palm.AbsoluteTransform.Translation;
            if (offset.LengthSquared() < 1e-10f) return;
            posedCollar = collar;
            animatedCollarOffset = collar.Translation;
            // A bone's Translation is expressed before its bind transform and parent.
            // TransformNormal converts only the displacement and preserves every joint rotation.
            var parentBasis = collar.BindTransform * collar.Parent.AbsoluteTransform;
            collar.Translation += Vector3.TransformNormal(offset, Matrix.Invert(parentBasis));
            posedCollarOffset = collar.Translation;
            collar.ComputeAbsoluteTransform();
        }

        static bool CanApply(MyCharacter character) =>
            character != null && !character.Closed && !character.IsDead &&
            MySession.Static?.LocalCharacter == character && !character.IsSitting && !character.IsOnLadder &&
            character.CurrentWeapon?.DefinitionId == Remote &&
            character.AnimationController?.SourceId.SubtypeName == "Default_Astronaut";

        readonly struct FingerPose
        {
            public readonly string Bone;
            public readonly Quaternion Orientation;

            public FingerPose(string bone, float x, float y, float z, float w)
            {
                Bone = bone;
                Orientation = Quaternion.Normalize(new Quaternion(x, y, z, w));
            }
        }
    }
}
