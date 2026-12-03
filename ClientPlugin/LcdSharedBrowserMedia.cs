using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Web.WebView2.Core;

namespace ELD.LcdYouTube
{
    internal struct LcdSharedBrowserAction
    {
        public string Source;
        public long AutoplayEpoch;
        public double Position, Duration;
        public bool Playing, SourceChanged, Seeked, PlaybackChanged;
    }

    internal sealed class LcdSharedBrowserMedia
    {
        static readonly long ClockFrequency = Stopwatch.Frequency;
        static readonly LcdText RedirectRejected = new LcdText("Общий экран: перенаправление ведёт на неподдерживаемый адрес",
            "Shared screen: redirect targets an unsupported address");
        static readonly LcdText HostRejected = new LcdText("Общий экран: адрес видео не подтверждён как публичный",
            "Shared screen: could not verify that the video address is public");
        const string Script = LcdSharedMediaScript.Guard;

        readonly object gate = new object();
        readonly Queue<LcdSharedBrowserAction> actions = new Queue<LcdSharedBrowserAction>();
        readonly Queue<bool> fullscreenActions = new Queue<bool>();
        Timeline target;
        int controlVersion;
        bool controlling, autoplayBlocked, localConsentPending;
        long fullscreenRevision = -1;
        long reporterRevision = -1, reporterEpoch = -1;
        bool autoplayReporter;
        bool fullscreenTarget;
        LcdText status;

        // The browser thread owns the WebView2 controller and the media observations.
        CoreWebView2 browser;
        Timeline followed, applied;
        int observedVersion = -1;
        long nextCorrection, nextFollow, inputUntil, replyUntil;
        string selectedSource, startedSelection, localPendingSource, fallbackSource;
        bool userRequestedPlay;
        bool? pendingFullscreen, lastFullscreenTarget;
        long fullscreenReplyUntil, nextFullscreenAttempt;
        string followingAddress, approvedDirectHost, pendingFollow;
        ulong? followingNavigation;
        int redirects;
        string resolvedHost;
        Task<bool> resolution;
        int deferredEvidence;
        long terminalEpoch = -1, observedEndEpoch = -1, proposalRevision = -1, nextTailAttempt, documentEpoch = -1;

        public void SetAutoplayReporter(bool allowed, long revision, long epoch)
        {
            lock (gate)
            {
                autoplayReporter = allowed;
                reporterRevision = revision;
                reporterEpoch = epoch;
            }
        }

        public bool IsAutoplayBlocked => Volatile.Read(ref autoplayBlocked);
        public bool IsLocalConsentPending => Volatile.Read(ref localConsentPending);
        public bool CanSendPageInput => HasControl() || IsLocalConsentPending;
        public string Status => Volatile.Read(ref status)?.Value;
        public bool NeedsControlReset
        {
            get { lock (gate) return controlVersion != observedVersion; }
        }

        public void SetControl(bool value)
        {
            lock (gate)
            {
                if (controlling == value) return;
                controlling = value;
                controlVersion++;
                actions.Clear();
                fullscreenActions.Clear();
            }
        }

        public void Apply(string source, bool playing, double position, long revision, long sourceEpoch, bool? reporter = null)
        {
            if (double.IsNaN(position) || double.IsInfinity(position)) return;
            if (!string.IsNullOrEmpty(source) && !LcdSharedMediaSource.TryParse(source, out source, out _)) return;
            lock (gate)
            {
                if (target != null && (sourceEpoch < target.Epoch || sourceEpoch == target.Epoch && revision < target.Revision)) return;
                if (reporter.HasValue)
                {
                    autoplayReporter = reporter.Value;
                    reporterRevision = revision;
                    reporterEpoch = sourceEpoch;
                }
                target = new Timeline(source, playing, Math.Max(0, position), revision, sourceEpoch, Stopwatch.GetTimestamp());
            }
        }

        public bool TryTakeAction(out LcdSharedBrowserAction action)
        {
            lock (gate)
            {
                if (actions.Count > 0)
                {
                    action = actions.Dequeue();
                    return true;
                }
                action = default;
                return false;
            }
        }

        public void ApplyFullscreen(bool enabled, long revision)
        {
            lock (gate)
            {
                if (revision < fullscreenRevision) return;
                fullscreenRevision = revision;
                fullscreenTarget = enabled;
            }
        }

        public bool TryTakeFullscreen(out bool enabled)
        {
            lock (gate)
            {
                if (fullscreenActions.Count > 0)
                {
                    enabled = fullscreenActions.Dequeue();
                    return true;
                }
                enabled = false;
                return false;
            }
        }

        public async Task AttachAsync(CoreWebView2 webView)
        {
            browser = webView;
            await browser.AddScriptToExecuteOnDocumentCreatedAsync(LcdSharedMediaScript.Install);
        }

        public void DocumentChanged()
        {
            documentEpoch = -1;
            applied = null;
            startedSelection = null;
            nextCorrection = 0;
            nextFullscreenAttempt = 0;
            Volatile.Write(ref autoplayBlocked, false);
            Volatile.Write(ref localConsentPending, false);
        }

        public string UserNavigation(string address)
        {
            if (!HasControl()) return null;
            long now = Stopwatch.GetTimestamp();
            inputUntil = now + 2 * ClockFrequency;
            ResetFollowNavigation();
            SetStatus(null);
            if (!Select(address)) return address;
            YouTubePlugin.Log("LCD shared browser accepted a media address; waiting for the player.");
            return selectedSource;
        }

        public void NavigationStarting(CoreWebView2NavigationStartingEventArgs args)
        {
            long now = Stopwatch.GetTimestamp();
            if (!args.IsRedirected && followingAddress != null && MatchesAddress(args.Uri, followingAddress))
            {
                followingNavigation = args.NavigationId;
                followingAddress = null;
                return;
            }
            if (args.IsRedirected && followingNavigation == args.NavigationId && approvedDirectHost != null)
            {
                string host = LcdPublicMediaHost.DirectHost(args.Uri);
                if (host == approvedDirectHost)
                {
                    LcdSharedMediaSource.TryParse(args.Uri, out fallbackSource, out _);
                    return;
                }

                // A different origin needs its own DNS check before WebView2 follows it.
                args.Cancel = true;
                if (host == null || ++redirects > 4)
                    SetStatus(RedirectRejected);
                else pendingFollow = args.Uri;
                return;
            }
            if (args.IsRedirected && selectedSource != null && HasControl()) Select(args.Uri, false);
            else if (args.IsUserInitiated && now <= inputUntil && HasControl()) Select(args.Uri);
        }

        public async Task ArmAsync(int x, int y, string keyLiteral)
        {
            if (!HasControl()) return;
            inputUntil = Stopwatch.GetTimestamp() + 2 * ClockFrequency;
            await ExecuteAsync(string.Format(CultureInfo.InvariantCulture, "arm({0},{1},{2})", x, y, keyLiteral));
        }

        public void BeginWatching() => userRequestedPlay = true;

        public Task ToggleFullscreenAsync()
        {
            bool enabled;
            lock (gate)
            {
                if (!controlling || controlVersion != observedVersion) return Task.CompletedTask;
                enabled = !(pendingFullscreen ?? fullscreenTarget);
            }
            if (!PublishFullscreen(observedVersion, enabled, Stopwatch.GetTimestamp())) return Task.CompletedTask;
            return SetNativeFullscreenAsync(enabled);
        }

        public async Task SynchronizeAsync(long now)
        {
            int version;
            bool leader, wantFullscreen, canReport;
            Timeline desired;
            lock (gate)
            {
                version = controlVersion;
                leader = controlling;
                desired = target;
                wantFullscreen = fullscreenTarget;
                canReport = autoplayReporter && desired != null && reporterEpoch == desired.Epoch && reporterRevision == desired.Revision;
            }

            bool roleChanged = observedVersion != version;
            if (roleChanged)
            {
                observedVersion = version;
                inputUntil = replyUntil = 0;
                selectedSource = startedSelection = localPendingSource = null;
                deferredEvidence = 0;
                pendingFullscreen = null;
                await ExecuteAsync("resetInput()");
            }

            LcdSharedMediaSource.TryParse(browser.Source, out var currentSource, out var currentId);
            bool sourceChanged = desired != null && (followed == null || desired.Epoch != followed.Epoch || desired.Source != followed.Source);
            string source = desired?.Source;
            bool matches = source != null && (source == currentSource || !sourceChanged && currentSource != null && currentSource == fallbackSource);
            if (sourceChanged)
            {
                terminalEpoch = observedEndEpoch = -1;
                proposalRevision = -1;
                nextTailAttempt = 0;
                if (!leader && desired.Source == null && followed?.Source != null)
                    await browser.ExecuteScriptAsync("document.querySelectorAll('video,audio').forEach(v=>v.pause())");
                followed = desired;
                fallbackSource = null;
                applied = null;
                userRequestedPlay = false;
                nextCorrection = nextFollow = 0;
                ResetFollowNavigation();
                SetStatus(null);
            }

            if (matches && currentId != null && documentEpoch != desired.Epoch)
            {
                string epoch = desired.Epoch.ToString(CultureInfo.InvariantCulture);
                if (await browser.ExecuteScriptAsync(Script + "?.observe('" + currentId + "','" + epoch + "')") == "true")
                    documentEpoch = desired.Epoch;
            }
            // A leader can browse independently until a supported video is deliberately selected.
            if (canReport && !sourceChanged && !matches && currentId != null && observedEndEpoch != desired.Epoch &&
                LcdSharedMediaSource.TryParse(source, out _, out var previousId) && previousId != null &&
                await browser.ExecuteScriptAsync(Script + "?.consumeEnded('" + previousId + "','" + desired.Epoch.ToString(CultureInfo.InvariantCulture) + "')") == "true")
                observedEndEpoch = terminalEpoch = desired.Epoch;
            bool awaitingNext = canReport && terminalEpoch == desired.Epoch;
            if (pendingFollow == null && !matches && source != null && !awaitingNext &&
                (sourceChanged || !leader && !IsLocalConsentPending && (roleChanged || now >= nextFollow)))
            {
                redirects = 0;
                pendingFollow = source;
            }
            if (pendingFollow != null)
            {
                string opening = pendingFollow;
                if (await FollowAsync(opening, now) && pendingFollow == opening) pendingFollow = null;
                Volatile.Write(ref autoplayBlocked, false);
                return;
            }

            string reported = await browser.ExecuteScriptAsync(Script + "?.read()");
            LcdSharedMediaSource.TryParse(browser.Source, out var afterSample, out _);
            if (currentSource != afterSample || !TryRead(reported, out var media)) return;
            Volatile.Write(ref localConsentPending, media.ConsentPending);
            if (media.ConsentPending)
            {
                Volatile.Write(ref autoplayBlocked, false);
                return;
            }

            if (leader && now <= inputUntil && !string.IsNullOrEmpty(media.Selected)) Select(media.Selected);
            if (awaitingNext && !matches && currentId != null && media.Identified && media.Ready &&
                observedEndEpoch != desired.Epoch)
            {
                terminalEpoch = -1;
                if (!leader) pendingFollow = source;
                return;
            }
            if (awaitingNext && !matches && currentId != null && media.Identified && media.Ready &&
                selectedSource != currentSource && desired.Revision != proposalRevision)
            {
                lock (gate)
                {
                    if (autoplayReporter && reporterEpoch == desired.Epoch && reporterRevision == desired.Revision &&
                        target?.Epoch == desired.Epoch && actions.Count < 16)
                    {
                        actions.Enqueue(new LcdSharedBrowserAction { Source = currentSource, AutoplayEpoch = desired.Epoch,
                            Position = media.Position, Duration = media.Duration });
                        proposalRevision = desired.Revision;
                    }
                }
                return;
            }
            if (leader && media.FullscreenAction.HasValue &&
                (matches || currentSource != null && (currentSource == selectedSource || currentSource == localPendingSource)) &&
                media.FullscreenAction.Value != (pendingFullscreen ?? wantFullscreen))
                PublishFullscreen(version, media.FullscreenAction.Value, now);
            if (matches && media.Identified)
                await FollowFullscreenAsync(wantFullscreen, leader, now);

            if (leader && selectedSource != null && selectedSource == currentSource && startedSelection != currentSource && !media.Identified &&
                Uri.TryCreate(browser.Source, UriKind.Absolute, out var url) && url.AbsolutePath.StartsWith("/shorts/", StringComparison.Ordinal))
            {
                startedSelection = currentSource;
                browser.Navigate(selectedSource);
                return;
            }
            if (leader && !media.Ready && media.Identified && selectedSource == currentSource && startedSelection != currentSource)
            {
                startedSelection = currentSource;
                await ExecuteActivatedAsync("apply(0,true,false,true)");
            }
            if (leader && media.Ready && currentSource != null && selectedSource == currentSource)
            {
                selectedSource = null;
                string host = LcdPublicMediaHost.DirectHost(currentSource);
                if (host != null && !await LcdPublicMediaHost.IsPublicAsync(host))
                {
                    SetStatus(HostRejected);
                    return;
                }
                SetStatus(null);
                Publish(version, new LcdSharedBrowserAction
                {
                    Source = currentSource, Position = media.Position, Duration = media.Duration,
                    Playing = media.Playing, SourceChanged = true
                });
                localPendingSource = currentSource;
                awaitingRevision = desired?.Revision ?? long.MinValue;
                replyUntil = now + 3 * ClockFrequency;
                return;
            }

            Volatile.Write(ref autoplayBlocked, matches && (desired.Playing || canReport) && media.Blocked);
            if (matches && !media.Ready && media.Identified && desired.Playing)
            {
                if (userRequestedPlay)
                {
                    userRequestedPlay = false;
                    await ExecuteActivatedAsync("apply(0,true,false,true)");
                }
                else if (!media.Blocked) await ExecuteAsync("apply(0,true,false,false)");
            }
            if (!matches || !media.Ready)
            {
                if (localPendingSource == currentSource && localPendingSource != null && media.Evidence != 0)
                    deferredEvidence |= media.Evidence;
                return;
            }
            if (localPendingSource == source && (sourceChanged || desired.Revision != awaitingRevision || now >= replyUntil))
            {
                localPendingSource = null;
                replyUntil = 0;
                media.Evidence |= deferredEvidence;
                deferredEvidence = 0;
            }
            else if (localPendingSource == source)
            {
                deferredEvidence |= media.Evidence;
                return;
            }

            double expected = Math.Min(media.Duration, PositionAt(desired, now));
            bool playing = desired.Playing && expected < media.Duration;
            if (leader && media.Evidence != 0)
            {
                bool seeks = (media.Evidence & 2) != 0;
                bool switches = (media.Evidence & 1) != 0 && (media.Playing != playing || now < replyUntil);
                if (seeks || switches)
                {
                    terminalEpoch = observedEndEpoch = -1;
                    Publish(version, new LcdSharedBrowserAction
                    {
                        Source = source, Position = media.Position, Duration = media.Duration,
                        Playing = media.Playing, Seeked = seeks, PlaybackChanged = switches
                    });
                    replyUntil = now + ClockFrequency * 2;
                    awaitingRevision = desired.Revision;
                    return;
                }
            }

            // Let a native click or drag finish before comparing the observation with the old timeline.
            if (leader && (media.GesturePending || now < replyUntil && awaitingRevision == desired.Revision) && !userRequestedPlay)
                return;
            // Let the website finish the old video and run its own Up Next countdown.
            // A server pause at the natural boundary can otherwise suppress the native ended event.
            if (canReport && currentId != null && expected >= media.Duration - 1.25 &&
                media.Position >= media.Duration - 1.25 && (media.Playing || media.Ended))
            {
                terminalEpoch = desired.Epoch;
                if (media.Ended) observedEndEpoch = desired.Epoch;
                applied = desired;
                return;
            }
            if (canReport && currentId != null && !desired.Playing && expected >= media.Duration - .05 &&
                observedEndEpoch != desired.Epoch)
            {
                // The server clock can finish before a buffering player, or elect a viewer stopped at the last frame.
                // Play the short tail so YouTube can fire ended and apply its own autoplay preference.
                if (userRequestedPlay || now >= nextTailAttempt && (nextTailAttempt == 0 || !media.Blocked))
                {
                    if (nextTailAttempt == 0) await ExecuteAsync("retryPlay()");
                    nextTailAttempt = now + 3 * ClockFrequency;
                    double tail = Math.Max(0, media.Duration - Math.Min(.75, media.Duration / 4));
                    bool seekTail = Math.Abs(media.Position - tail) > .15;
                    string call = "apply(" + Number(tail) + ",true," + Literal(seekTail) + "," + Literal(userRequestedPlay) + ")";
                    if (userRequestedPlay) await ExecuteActivatedAsync(call);
                    else await ExecuteAsync(call);
                    userRequestedPlay = false;
                }
                return;
            }
            if (media.Duration - expected > 1.25 || !canReport && !desired.Playing) terminalEpoch = observedEndEpoch = -1;
            if (!leader && !canReport && !playing && currentId != null && expected >= media.Duration && !media.Ended)
                expected = Math.Max(0, media.Duration - .05);
            bool discontinuity = applied == null || applied.Playing != desired.Playing ||
                applied.Revision != desired.Revision && Math.Abs(PositionAt(applied, now) - PositionAt(desired, now)) > 0.24;
            bool activated = userRequestedPlay;
            userRequestedPlay = false;
            double drift = Math.Abs(media.Position - expected);
            bool move = activated || (discontinuity ? drift > 0.18 : media.Stable && now >= nextCorrection && drift > 0.6);
            if (discontinuity || move || media.Playing != playing)
            {
                string call = "apply(" + Number(expected) + "," + Literal(playing) + "," + Literal(move) + "," + Literal(activated) + ")";
                if (activated) await ExecuteActivatedAsync(call);
                else await ExecuteAsync(call);
                if (move) nextCorrection = now + 4 * ClockFrequency;
            }
            applied = desired;
        }

        long awaitingRevision;

        async Task<bool> FollowAsync(string address, long now)
        {
            string host = LcdPublicMediaHost.DirectHost(address);
            if (host != null)
            {
                if (resolvedHost != host || resolution == null)
                {
                    resolvedHost = host;
                    resolution = LcdPublicMediaHost.IsPublicAsync(host);
                }
                if (!resolution.IsCompleted) return false;
                bool allowed = await resolution;
                resolution = null;
                if (!allowed)
                {
                    nextFollow = now + 8 * ClockFrequency;
                    SetStatus(HostRejected);
                    return true;
                }
            }

            if (address != followed.Source)
                LcdSharedMediaSource.TryParse(address, out fallbackSource, out _);
            SetStatus(null);
            nextFollow = now + 8 * ClockFrequency;
            followingAddress = address;
            approvedDirectHost = host;
            browser.Navigate(address);
            return true;
        }

        async Task FollowFullscreenAsync(bool enabled, bool leader, long now)
        {
            if (pendingFullscreen.HasValue)
            {
                if (leader && pendingFullscreen.Value != enabled && now < fullscreenReplyUntil) return;
                pendingFullscreen = null;
            }
            if (lastFullscreenTarget != enabled)
            {
                lastFullscreenTarget = enabled;
                nextFullscreenAttempt = 0;
            }
            if (now < nextFullscreenAttempt || browser.ContainsFullScreenElement == enabled) return;
            nextFullscreenAttempt = now + ClockFrequency;
            await SetNativeFullscreenAsync(enabled);
        }

        Task SetNativeFullscreenAsync(bool enabled) => ExecuteActivatedAsync("fullscreen(" + Literal(enabled) + ")");

        void ResetFollowNavigation()
        {
            followingAddress = approvedDirectHost = pendingFollow = resolvedHost = null;
            followingNavigation = null;
            resolution = null;
            redirects = 0;
        }

        void SetStatus(LcdText value) => Volatile.Write(ref status, value);

        static bool MatchesAddress(string address, string known) =>
            LcdSharedMediaSource.TryParse(address, out var canonical, out _) &&
            LcdSharedMediaSource.TryParse(known, out var expected, out _) && canonical == expected;

        static double PositionAt(Timeline timeline, long now) => timeline.Position +
            (timeline.Playing ? Math.Max(0, now - timeline.At) / (double)ClockFrequency : 0);

        bool Select(string address, bool clear = true)
        {
            if (!LcdSharedMediaSource.TryParse(address, out var current, out _))
            {
                if (clear) selectedSource = null;
                return false;
            }
            selectedSource = current;
            return true;
        }

        void Publish(int version, LcdSharedBrowserAction action)
        {
            lock (gate)
            {
                if (!controlling || version != controlVersion) return;
                if (actions.Count == 16) actions.Dequeue();
                actions.Enqueue(action);
            }
        }

        bool PublishFullscreen(int version, bool enabled, long now)
        {
            lock (gate)
            {
                if (!controlling || version != controlVersion) return false;
                if (fullscreenActions.Count == 8) fullscreenActions.Dequeue();
                fullscreenActions.Enqueue(enabled);
            }
            pendingFullscreen = enabled;
            fullscreenReplyUntil = now + 2 * ClockFrequency;
            return true;
        }

        bool HasControl()
        {
            lock (gate) return controlling && controlVersion == observedVersion;
        }

        Task ExecuteAsync(string call) => browser.ExecuteScriptAsync(Script + "?." + call);

        Task ExecuteActivatedAsync(string call) => browser.CallDevToolsProtocolMethodAsync("Runtime.evaluate",
            "{\"expression\":\"" + Script + "?." + call + "\",\"userGesture\":true}");

        static string Number(double number) => number.ToString("R", CultureInfo.InvariantCulture);
        static string Literal(bool value) => value ? "true" : "false";

        static bool TryRead(string json, out Media media)
        {
            media = default;
            if (json == null || json.Length < 2 || json[0] != '"' || json[json.Length - 1] != '"') return false;
            string[] parts = json.Substring(1, json.Length - 2).Split('|');
            if (parts.Length != 13 || parts[0].Length > LcdBrowserAddress.MaxInputLength * 9 ||
                !double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out media.Position) ||
                !double.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out media.Duration) ||
                !int.TryParse(parts[5], NumberStyles.None, CultureInfo.InvariantCulture, out media.Evidence) ||
                double.IsNaN(media.Position) || double.IsInfinity(media.Position) || media.Position < 0 ||
                double.IsNaN(media.Duration) || double.IsInfinity(media.Duration) || media.Duration < 0 || media.Evidence > 3)
                return false;
            media.Selected = Uri.UnescapeDataString(parts[0]);
            media.Ready = parts[1] == "1";
            media.Playing = parts[4] == "1";
            media.Stable = parts[6] == "1";
            media.Blocked = parts[7] == "1";
            media.Identified = parts[8] == "1";
            media.GesturePending = parts[9] == "1";
            media.ConsentPending = parts[10] == "1";
            media.FullscreenAction = parts[11] == "1" ? true : parts[11] == "0" ? false : (bool?)null;
            media.Ended = parts[12] == "1";
            return true;
        }

        struct Media
        {
            public string Selected;
            public double Position, Duration;
            public int Evidence;
            public bool? FullscreenAction;
            public bool Playing, Ready, Stable, Blocked, Identified, GesturePending, ConsentPending, Ended;
        }

        sealed class Timeline
        {
            public readonly string Source;
            public readonly bool Playing;
            public readonly double Position;
            public readonly long Revision, Epoch, At;

            public Timeline(string source, bool playing, double position, long revision, long epoch, long at)
            {
                Source = source;
                Playing = playing;
                Position = position;
                Revision = revision;
                Epoch = epoch;
                At = at;
            }
        }
    }
}
