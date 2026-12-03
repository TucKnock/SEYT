using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Threading.Tasks;

namespace ELD.LcdYouTube
{
    internal sealed class LcdSharedViewing
    {
        const string Version = "share-v1";
        static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

        readonly Action<string[]> send;
        readonly List<SponsorReport> reports = new List<SponsorReport>();
        long panel, token, nextOpen, nextHeartbeat, controlLease, sponsorAttemptEpoch, sponsorRetryAt;
        bool interacting, opened, denied;
        bool hadControl;
        Snapshot snapshot, appliedSnapshot;
        SponsorReport pendingSponsor;
        long pageSequence, pageRevision, pageGeneration, pageEpoch;
        long watchedUntil, producerLease;
        bool watchingPassively;
        long autoplayGeneration, autoplayRevision, autoplayEpoch;
        bool autoplayReporter;
        ulong pageOwner;
        LcdSharedPageFrame page, appliedPage;

        sealed class Snapshot
        {
            public long Generation, Revision, Lease, Position, LocalAnchor, Duration, SourceEpoch, OpenToken;
            public ulong Owner;
            public string Kind, Source, Address;
            public bool Playing, SponsorsPending, Fullscreen;

            public double PositionAt(long now)
            {
                double elapsed = Playing ? Math.Max(0, (now - LocalAnchor) / (double)TimeSpan.TicksPerSecond) : 0;
                return Math.Min(Duration / 1000d, Position / 1000d + elapsed);
            }
        }

        sealed class SponsorReport
        {
            public long Panel, Token, Generation, Lease, SourceEpoch;
            public string Source;
            public Task<string> Result;
        }

        public LcdSharedViewing(Action<string[]> send) => this.send = send;

        public bool Enabled { get; private set; }
        public bool Unavailable { get; private set; }

        public void Open(long panelId, long openToken)
        {
            panel = panelId;
            token = openToken;
            interacting = true;
            watchingPassively = false;
            denied = opened = hadControl = Unavailable = false;
            long now = Stopwatch.GetTimestamp();
            nextOpen = nextHeartbeat = now + 2 * Stopwatch.Frequency;
            Send("open", panel, token);
        }

        public void Watch(long panelId, long opening)
        {
            panel = panelId;
            token = opening;
            interacting = opened = denied = hadControl = Unavailable = false;
            watchingPassively = true;
            watchedUntil = Stopwatch.GetTimestamp() + 8 * Stopwatch.Frequency;
            Send("watch", panel, token);
        }

        public void Close()
        {
            if (!interacting) return;
            interacting = opened = denied = hadControl = false;
            Send("close", panel, token);
        }

        public void Leave()
        {
            if (panel == 0) return;
            long previousPanel = panel, previousToken = token;
            interacting = opened = denied = hadControl = false;
            panel = token = sponsorAttemptEpoch = sponsorRetryAt = 0;
            snapshot = appliedSnapshot = null;
            page = appliedPage = null;
            pageRevision = pageGeneration = pageEpoch = 0;
            producerLease = 0;
            autoplayReporter = false;
            autoplayGeneration = autoplayRevision = autoplayEpoch = 0;
            watchingPassively = false;
            pendingSponsor = null;
            Unavailable = false;
            Send("leave", previousPanel, previousToken);
        }

        public void Reset()
        {
            Leave();
            reports.Clear();
            Enabled = false;
        }

        public void Receive(string[] fields)
        {
            if (fields.Length < 3 || fields[0] != Version) return;
            if (fields[1] == "enabled" && fields.Length == 3)
            {
                Enabled = fields[2] == "1";
                return;
            }
            if (panel == 0 || !Number(fields[2], out long id) || id != panel) return;
            if (fields[1] == "unavailable" && fields.Length == 3)
            {
                Unavailable = true;
                return;
            }
            if (fields[1] == "autoplay" && fields.Length == 7 &&
                Number(fields[3], out long autoGen) && Number(fields[4], out long autoRev) &&
                Number(fields[5], out long autoEpoch) && (fields[6] == "0" || fields[6] == "1"))
            {
                if (autoGen == autoplayGeneration && autoRev < autoplayRevision) return;
                autoplayGeneration = autoGen;
                autoplayRevision = autoRev;
                autoplayEpoch = autoEpoch;
                autoplayReporter = fields[6] == "1";
                return;
            }
            if (fields[1] == "page")
            {
                if (fields.Length != 13 || !Number(fields[3], out long gen) || !Number(fields[4], out long epoch) ||
                    !Number(fields[5], out long recipient) || interacting && recipient != token ||
                    !Number(fields[6], out long serial) || pageGeneration == gen && serial <= pageRevision ||
                    !ulong.TryParse(fields[7], NumberStyles.None, Invariant, out ulong sender) ||
                    !Number(fields[9], out long x) || !Number(fields[10], out long y) || fields[12].Length > 65536) return;
                pageGeneration = gen;
                pageRevision = serial;
                pageEpoch = epoch;
                pageOwner = sender;
                page = new LcdSharedPageFrame { Address = fields[8], ScrollX = x, ScrollY = y,
                    Fullscreen = fields[11] == "1", Payload = fields[12] };
                return;
            }
            if (fields.Length == 4 && Number(fields[3], out long responseToken) && responseToken == token)
            {
                if (fields[1] == "opened") opened = interacting || watchingPassively;
                if (fields[1] == "denied") denied = interacting;
                return;
            }
            if (fields[1] != "state" || fields.Length != 17 ||
                !Number(fields[3], out long generation) || generation == 0 ||
                !Number(fields[4], out long revision) ||
                !ulong.TryParse(fields[5], NumberStyles.None, Invariant, out ulong owner) ||
                !Number(fields[6], out long lease) || !Number(fields[10], out long position) ||
                !Number(fields[11], out long anchor) || !Number(fields[12], out long duration) ||
                !Number(fields[13], out long sourceEpoch) || !Number(fields[14], out long activeToken) ||
                (fields[16] != "0" && fields[16] != "1")) return;
            if (interacting && activeToken != token) return;
            if (snapshot != null && (generation != snapshot.Generation || revision < snapshot.Revision)) return;
            snapshot = new Snapshot
            {
                Generation = generation, Revision = revision, Owner = owner, Lease = lease,
                Kind = fields[7], Source = fields[8], Playing = fields[9] == "1", Position = position,
                LocalAnchor = anchor, Duration = duration, SourceEpoch = sourceEpoch, OpenToken = activeToken,
                SponsorsPending = fields[15] == "1", Fullscreen = fields[16] == "1",
                Address = fields[7] == "youtube" ? "https://www.youtube.com/watch?v=" + fields[8] : fields[8]
            };
        }

        public void Tick(LcdSurfaceBrowserView view, ulong player, Func<ulong, string> playerName, Action releaseInput, long utcNow)
        {
            SendSponsorReports();
            if (panel == 0 || view == null) return;
            if (watchingPassively && !opened && Stopwatch.GetTimestamp() >= watchedUntil) { Unavailable = true; return; }
            if (denied) releaseInput();
            if (interacting)
            {
                long now = Stopwatch.GetTimestamp();
                if (!opened && now >= nextOpen)
                {
                    nextOpen = now + 2 * Stopwatch.Frequency;
                    Send("open", panel, token);
                }
                if (now >= nextHeartbeat)
                {
                    nextHeartbeat = now + 2 * Stopwatch.Frequency;
                    Send("heartbeat", panel, token);
                }
            }
            var state = snapshot;
            bool controls = opened && interacting && state != null && state.Owner != 0 && state.Owner == player &&
                state.Lease > 0 && state.OpenToken == token;
            if (interacting && controls != hadControl)
                YouTubePlugin.Log("LCD " + panel + " shared control=" + controls + " token=" + token);
            if (controls && hadControl && state.Lease != controlLease)
            {
                view.SetSharedRole(false, interacting, null);
                hadControl = false;
            }
            controlLease = controls ? state.Lease : 0;
            if (controls) producerLease = state.Lease;
            else if (state?.Owner > 0 && state.Owner != player) producerLease = 0;
            bool background = !interacting && !watchingPassively && state?.Owner == 0 && producerLease > 0;
            view.Browser.SetBackgroundPublisher(background);
            string owner = interacting && !controls && state?.Owner > 0 ? playerName(state.Owner) : null;
            view.SetSharedRole(controls, interacting, owner);
            bool reportNext = state != null && autoplayReporter && state.Generation == autoplayGeneration &&
                state.Revision == autoplayRevision && state.SourceEpoch == autoplayEpoch && state.Kind == "youtube";
            if (state != null && state != appliedSnapshot)
            {
                appliedSnapshot = state;
                if (state.Kind == "page")
                    view.Browser.ApplySharedMedia(null, false, 0, state.Revision, state.SourceEpoch);
                else if (!string.IsNullOrEmpty(state.Address))
                    view.Browser.ApplySharedMedia(state.Address, state.Playing, state.PositionAt(utcNow), state.Revision, state.SourceEpoch, reportNext);
                view.Browser.ApplySharedFullscreen(state.Fullscreen, state.Revision);
                ConfirmSponsorLookup(state);
            }
            else view.Browser.SetAutoplayReporter(reportNext, state?.Revision ?? 0, state?.SourceEpoch ?? 0);
            var currentPage = state != null && pageGeneration == state.Generation && pageEpoch == state.SourceEpoch &&
                (pageOwner != player || producerLease == 0) ? page : null;
            if (currentPage != appliedPage)
            {
                view.Browser.SetSharedPage(currentPage);
                appliedPage = currentPage;
            }
            var outgoing = view.Browser.TakeSharedPage();
            if (outgoing != null && (controls && hadControl || background) &&
                outgoing.Timeline == (state.Kind == "page" || string.IsNullOrEmpty(state.Address) ? null : state.Address))
            {
                LcdSharedMediaSource.TryParse(outgoing.Address, out string canonical, out string nextYoutube);
                bool keepMedia = state.Kind != "page" && canonical != null && canonical == state.Address;
                // A native YouTube transition is a new timed media source. Don't race it with a still-page snapshot.
                bool ending = state.Kind == "youtube" && nextYoutube != null && !keepMedia &&
                    state.PositionAt(utcNow) >= state.Duration / 1000d - 1.5;
                if (!ending && (keepMedia || outgoing.Payload.Length > 0))
                    send(new[] { Version, "page", Format(panel), Format(token), Format(state.Generation), Format(background ? producerLease : state.Lease),
                        Format(state.SourceEpoch), Format(++pageSequence), outgoing.Address, Format(outgoing.ScrollX),
                        Format(outgoing.ScrollY), keepMedia ? "1" : "0", outgoing.Fullscreen ? "1" : "0", outgoing.Payload });
            }
            for (int i = 0; i < 16 && view.Browser.TryTakeSharedAction(out var action); i++)
            {
                if (action.AutoplayEpoch > 0)
                {
                    if (reportNext && action.AutoplayEpoch == state.SourceEpoch) SubmitAutoplay(state, action);
                }
                else if (controls && hadControl) Submit(state, action);
            }
            for (int i = 0; i < 16 && view.Browser.TryTakeSharedFullscreen(out bool fullscreen); i++)
                if (controls && hadControl)
                    send(new[] { Version, "fullscreen", Format(panel), Format(token), Format(state.Generation),
                        Format(state.Lease), fullscreen ? "1" : "0" });
            if (controls && !hadControl) sponsorRetryAt = Stopwatch.GetTimestamp() + 7 * Stopwatch.Frequency;
            if ((controls || reportNext) && state.SponsorsPending && state.Kind == "youtube" && sponsorAttemptEpoch != state.SourceEpoch &&
                pendingSponsor == null && Stopwatch.GetTimestamp() >= sponsorRetryAt)
            {
                StartSponsorLookup(new SponsorReport { Panel = panel, Token = token, Generation = state.Generation,
                    Lease = controls ? state.Lease : 0, Source = state.Source, SourceEpoch = state.SourceEpoch }, state.Duration);
            }
            hadControl = controls;
        }

        public void TickWithoutView() => SendSponsorReports();

        void SubmitAutoplay(Snapshot state, LcdSharedBrowserAction action)
        {
            if (!LcdSharedMediaSource.TryParse(action.Source, out _, out string id) || id == null || id == state.Source ||
                !Milliseconds(action.Position, out long position) || !Milliseconds(action.Duration, out long duration) || duration == 0) return;
            pendingSponsor = new SponsorReport { Panel = panel, Token = token, Generation = state.Generation,
                Lease = 0, Source = id, SourceEpoch = state.SourceEpoch };
            send(new[] { Version, "autonext", Format(panel), Format(token), Format(state.Generation), Format(state.Revision),
                Format(state.SourceEpoch), id, Format(Math.Min(position, duration)), Format(duration) });
        }

        void Submit(Snapshot state, LcdSharedBrowserAction action)
        {
            if (!LcdSharedMediaSource.TryParse(action.Source, out string source, out string videoId) ||
                !Milliseconds(action.Position, out long position)) return;
            source = videoId ?? source;
            string[] header = { Version, "", Format(panel), Format(token), Format(state.Generation), Format(state.Lease) };
            if (state.Kind == "page" || !string.Equals(source, state.Source, StringComparison.Ordinal))
            {
                if (!action.SourceChanged || !Milliseconds(action.Duration, out long duration) || duration == 0) return;
                string kind = videoId != null ? "youtube" : new Uri(source).AbsolutePath.EndsWith(".webm", StringComparison.OrdinalIgnoreCase) ? "webm" : "mp4";
                YouTubePlugin.Log("LCD " + panel + " shared source selected: " + kind + " token=" + token);
                pendingSponsor = videoId == null ? null : new SponsorReport
                {
                    Panel = panel, Token = token, Generation = state.Generation, Lease = state.Lease,
                    Source = videoId, SourceEpoch = state.SourceEpoch
                };
                SendCommand(header, "load", kind, source, Format(Math.Min(position, duration)), Format(duration), action.Playing ? "1" : "0");
            }
            else
            {
                string target = Format(Math.Min(position, state.Duration));
                bool transportChanged = action.PlaybackChanged || (action.SourceChanged && action.Playing != state.Playing);
                if (transportChanged && !action.Playing) SendCommand(header, "pause", target);
                if (action.Seeked || action.SourceChanged) SendCommand(header, "seek", target);
                if (transportChanged && action.Playing) SendCommand(header, "play", target);
            }
        }

        void ConfirmSponsorLookup(Snapshot state)
        {
            var report = pendingSponsor;
            if (report == null || report.SourceEpoch >= state.SourceEpoch) return;
            pendingSponsor = null;
            if (state.Kind != "youtube" || report.Source != state.Source || !state.SponsorsPending) return;
            report.SourceEpoch = state.SourceEpoch;
            StartSponsorLookup(report, state.Duration);
        }

        void StartSponsorLookup(SponsorReport report, long duration)
        {
            sponsorAttemptEpoch = report.SourceEpoch;
            report.Result = LcdSharedSponsors.LookupAsync(report.Source, duration);
            reports.Add(report);
        }

        void SendSponsorReports()
        {
            for (int i = reports.Count - 1; i >= 0; i--)
            {
                var report = reports[i];
                if (!report.Result.IsCompleted) continue;
                reports.RemoveAt(i);
                string segments = report.Result.Status == TaskStatus.RanToCompletion ? report.Result.Result : null;
                if (segments == null)
                {
                    if (report.Panel == panel && snapshot?.SourceEpoch == report.SourceEpoch)
                    {
                        sponsorAttemptEpoch = 0;
                        sponsorRetryAt = Stopwatch.GetTimestamp() + 15 * Stopwatch.Frequency;
                    }
                    continue;
                }
                send(new[] { Version, "sponsors", Format(report.Panel), Format(report.Token), Format(report.Generation),
                    Format(report.Lease), Format(report.SourceEpoch), report.Source, segments });
            }
        }

        void Send(string operation, long screen, long opening) => send(new[] { Version, operation, Format(screen), Format(opening) });

        void SendCommand(string[] header, string operation, params string[] parameters)
        {
            var message = new string[header.Length + parameters.Length];
            header.CopyTo(message, 0);
            message[1] = operation;
            parameters.CopyTo(message, header.Length);
            send(message);
        }

        static string Format(long value) => value.ToString(Invariant);

        static bool Number(string value, out long number) => long.TryParse(value, NumberStyles.None, Invariant, out number);

        static bool Milliseconds(double seconds, out long milliseconds)
        {
            milliseconds = 0;
            if (!(seconds >= 0) || double.IsInfinity(seconds) || seconds >= long.MaxValue / 1000d) return false;
            milliseconds = (long)Math.Round(seconds * 1000d);
            return true;
        }
    }
}
