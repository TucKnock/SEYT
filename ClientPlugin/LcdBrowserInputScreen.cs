using System;
using System.Collections.Generic;
using System.Text;
using Sandbox.Graphics;
using Sandbox.Graphics.GUI;
using VRage.Input;
using VRageMath;

namespace ELD.LcdYouTube
{
    internal sealed class LcdBrowserInputScreen : MyGuiScreenBase
    {
        readonly Action<float, float> move;
        readonly Action<bool> left;
        readonly Action<int> scroll;
        readonly Action<string> text;
        readonly Action<MyKeys, bool> key;
        readonly Action close;
        readonly Func<Vector2, Vector2> mapPointer;
        readonly List<MyKeys> pressed = new List<MyKeys>();
        readonly List<MyKeys> sent = new List<MyKeys>();
        readonly StringBuilder typed = new StringBuilder();
        Vector2 pointer = new Vector2(float.NaN);
        bool leftHeld;

        public long PanelId { get; }

        public LcdBrowserInputScreen(long panelId, Action<float, float> move, Action<bool> left, Action<int> scroll,
            Action<string> text, Action<MyKeys, bool> key, Action close, Func<Vector2, Vector2> mapPointer = null)
            : base(isTopMostScreen: true)
        {
            PanelId = panelId;
            this.move = move;
            this.left = left;
            this.scroll = scroll;
            this.text = text;
            this.key = key;
            this.close = close;
            this.mapPointer = mapPointer;
            CanHideOthers = false;
            EnabledBackgroundFade = false;
            DrawMouseCursor = true;
            SkipTransition = true;
        }

        public override string GetFriendlyName() => "YouTubeLCDBrowserInput";

        public override void HandleInput(bool receivedFocusInThisUpdate)
        {
            if (!IsLoaded || State != MyGuiScreenState.OPENED) return;
            var input = MyInput.Static;
            if (input.IsNewKeyPressed(MyKeys.Escape))
            {
                Canceling();
                return;
            }

            Vector2 guiPointer = MyGuiManager.MouseCursorPosition;
            Vector2 uv = mapPointer == null ? guiPointer
                : mapPointer(MyGuiManager.GetScreenCoordinateFromNormalizedCoordinate(guiPointer));
            if (!uv.IsValid() || input.IsJoystickLastUsed) uv = new Vector2(-1);
            bool onPanel = uv.X >= 0 && uv.X <= 1 && uv.Y >= 0 && uv.Y <= 1;
            if (!onPanel && leftHeld) ReleasePointer();
            if (uv != pointer)
            {
                pointer = uv;
                move(uv.X, uv.Y);
            }
            if (receivedFocusInThisUpdate) return;
            if (onPanel && input.IsNewLeftMousePressed())
            {
                left(true);
                leftHeld = true;
            }
            if (leftHeld && !input.IsLeftMousePressed()) ReleasePointer();
            int wheel = input.DeltaMouseScrollWheelValue();
            if (onPanel && wheel != 0) scroll(wheel);

            ReleaseKeys(onlyReleased: true);
            pressed.Clear();
            input.GetPressedKeys(pressed);
            ForwardKeys(input, modifiers: true);
            ForwardKeys(input, modifiers: false);
            typed.Clear();
            foreach (char character in input.TextInput)
                if (!char.IsControl(character)) typed.Append(character);
            if (typed.Length > 0) text(typed.ToString());
            if (input.IsNewKeyPressed(MyKeys.Enter))
            {
                key(MyKeys.Enter, true);
                sent.Add(MyKeys.Enter);
            }
        }

        void ForwardKeys(IMyInput input, bool modifiers)
        {
            foreach (MyKeys current in pressed)
            {
                if (current == MyKeys.Escape || current == MyKeys.Enter || IsModifier(current) != modifiers
                    || !input.IsNewKeyPressed(current)) continue;
                key(current, true);
                sent.Add(current);
            }
        }

        static bool IsModifier(MyKeys value)
        {
            return value == MyKeys.Control || value == MyKeys.Shift || value == MyKeys.Alt
                || (value >= MyKeys.LeftShift && value <= MyKeys.RightAlt);
        }

        void ReleaseKeys(bool onlyReleased)
        {
            // Reverse press order releases a chord's primary key before its modifiers.
            for (int index = sent.Count - 1; index >= 0; index--)
            {
                MyKeys current = sent[index];
                if (onlyReleased && MyInput.Static.IsKeyPress(current)) continue;
                sent.RemoveAt(index);
                key(current, false);
            }
        }

        void ReleasePointer()
        {
            leftHeld = false;
            left(false);
        }

        public override void InputLost()
        {
            if (leftHeld) ReleasePointer();
            ReleaseKeys(onlyReleased: false);
            if (pointer == new Vector2(-1)) return;
            pointer = new Vector2(-1);
            move(-1, -1);
        }

        protected override void OnClosed()
        {
            InputLost();
            base.OnClosed();
            close();
        }
    }
}
