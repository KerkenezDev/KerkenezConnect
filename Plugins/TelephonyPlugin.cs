using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using KerkenezConnect.Common;
using KerkenezConnect.Models;
using KerkenezConnect.Network;
using KerkenezConnect.Services;
using Windows.Media.Control;

namespace KerkenezConnect.Plugins
{
    public class TelephonyPlugin : IPlugin
    {
        private static readonly string[] _supportedTypes = { "kdeconnect.telephony" };

        public string PluginId => "kdeconnect.telephony";
        public IEnumerable<string> SupportedPacketTypes => _supportedTypes;

        private readonly ConfigService _configService;
        private readonly Pairing.PairingManager? _pairingManager;
        private readonly Func<string, string, string?>? _contactNameResolver;
        private readonly SemaphoreSlim _mediaLock = new(1, 1);
        private readonly HashSet<string> _pausedSessionAppIds = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<GlobalSystemMediaTransportControlsSession> _pausedSessions = new();
        private bool _wasMediaPausedByCall;
        private string? _activeCallEvent;

        public TelephonyPlugin(
            ConfigService configService,
            Pairing.PairingManager? pairingManager = null,
            Func<string, string, string?>? contactNameResolver = null)
        {
            _configService = configService;
            _pairingManager = pairingManager;
            _contactNameResolver = contactNameResolver;
        }

        public async Task HandlePacketAsync(DeviceSession session, string packetType, JsonElement rawBody, long packetId)
        {
            if (packetType != "kdeconnect.telephony") return;

            // Retrieve per-device settings
            TrustedDevice? dev = null;
            if (_pairingManager != null && _pairingManager.TryGetDevice(session.DeviceId, out var d))
            {
                dev = d;
            }

            bool deviceNotifsEnabled = dev?.EnableNotifications ?? true;
            bool deviceToastsEnabled = dev?.ShowDesktopNotifications ?? true;
            bool pauseMedia = _configService.Settings.PauseMediaDuringCalls && (dev?.PauseMediaOnCalls ?? true);
            bool isQuiet = _configService.Settings.QuietNotifications || (dev?.QuietNotifications ?? false);
            bool allowToast = _configService.Settings.SendDesktopNotifications &&
                              _configService.Settings.EnableTrayNotifications &&
                              deviceNotifsEnabled &&
                              deviceToastsEnabled;

            string evt = rawBody.TryGetProperty("event", out var evProp) ? evProp.GetString() ?? "" : "";
            string phoneNumber = rawBody.TryGetProperty("phoneNumber", out var pnProp) ? pnProp.GetString() ?? "" : "";
            string contactName = rawBody.TryGetProperty("contactName", out var cnProp) ? cnProp.GetString() ?? "" : "";

            if (string.IsNullOrWhiteSpace(contactName) && !string.IsNullOrWhiteSpace(phoneNumber) && _contactNameResolver != null)
            {
                try
                {
                    contactName = _contactNameResolver(session.DeviceId, phoneNumber) ?? "";
                }
                catch { }
            }

            string callerDisplay = !string.IsNullOrWhiteSpace(contactName) ? contactName :
                                   !string.IsNullOrWhiteSpace(phoneNumber) ? phoneNumber : "Unknown Caller";

            bool isCancel = false;
            if (rawBody.TryGetProperty("isCancel", out var cancelProp))
            {
                if (cancelProp.ValueKind == JsonValueKind.True)
                {
                    isCancel = true;
                }
                else if (cancelProp.ValueKind == JsonValueKind.False)
                {
                    isCancel = false;
                }
                else if (cancelProp.ValueKind == JsonValueKind.String &&
                         bool.TryParse(cancelProp.GetString(), out var parsedBool))
                {
                    isCancel = parsedBool;
                }
                else if (cancelProp.ValueKind == JsonValueKind.Number &&
                         cancelProp.TryGetInt32(out var num))
                {
                    isCancel = num != 0;
                }
            }

            EventBus.Publish(new LogMessageEvent("INFO", "TELEPHONY", $"[{session.DeviceName}] Call event: '{evt}' (isCancel={isCancel}) from {callerDisplay}"));

            string evtLower = evt.ToLowerInvariant();

            // When isCancel is true, the active telephony event has completed/dismissed
            if (isCancel)
            {
                _activeCallEvent = null;
                EventBus.Publish(new LogMessageEvent("INFO", "TELEPHONY", $"[{session.DeviceName}] Call '{evt}' ended/canceled."));

                if (pauseMedia)
                {
                    await ResumeMediaAsync();
                }
                return;
            }

            switch (evtLower)
            {
                case "ringing":
                    _activeCallEvent = "ringing";
                    if (allowToast)
                    {
                        NotificationService.ShowToast(
                            "Incoming Phone Call",
                            $"Incoming call from {callerDisplay}",
                            session.DeviceName,
                            ToastIcon.Info,
                            isQuiet: isQuiet,
                            isPersistent: true,
                            deviceId: session.DeviceId,
                            deviceName: session.DeviceName);
                    }

                    if (pauseMedia)
                    {
                        await PauseMediaAsync();
                    }
                    break;

                case "talking":
                case "dialing":
                case "calling":
                    _activeCallEvent = evtLower;
                    if (pauseMedia)
                    {
                        await PauseMediaAsync();
                    }
                    break;

                case "missedcall":
                    _activeCallEvent = null;
                    if (allowToast)
                    {
                        NotificationService.ShowToast(
                            "Missed Call",
                            $"Missed call from {callerDisplay}",
                            session.DeviceName,
                            ToastIcon.Warning,
                            isQuiet: isQuiet,
                            isPersistent: true,
                            deviceId: session.DeviceId,
                            deviceName: session.DeviceName);
                    }

                    if (pauseMedia)
                    {
                        await ResumeMediaAsync();
                    }
                    break;

                case "canceled":
                case "ended":
                    _activeCallEvent = null;
                    if (pauseMedia)
                    {
                        await ResumeMediaAsync();
                    }
                    break;
            }
        }

        private async Task PauseMediaAsync()
        {
            await _mediaLock.WaitAsync();
            try
            {
                if (_wasMediaPausedByCall) return; // Already paused for this call

                var sessionManager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
                if (sessionManager == null) return;

                // Collect all distinct media sessions across Windows
                var sessionList = new List<GlobalSystemMediaTransportControlsSession>();
                var allSessions = sessionManager.GetSessions();
                if (allSessions != null)
                {
                    sessionList.AddRange(allSessions);
                }

                var currentSession = sessionManager.GetCurrentSession();
                if (currentSession != null && !sessionList.Any(s => s.SourceAppUserModelId == currentSession.SourceAppUserModelId))
                {
                    sessionList.Add(currentSession);
                }

                _pausedSessions.Clear();
                _pausedSessionAppIds.Clear();
                var pausedAppNames = new List<string>();

                foreach (var s in sessionList)
                {
                    try
                    {
                        var playbackInfo = s.GetPlaybackInfo();
                        if (playbackInfo != null && playbackInfo.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing)
                        {
                            bool paused = false;
                            if (playbackInfo.Controls?.IsPauseEnabled == true)
                            {
                                paused = await s.TryPauseAsync();
                            }
                            else if (playbackInfo.Controls?.IsStopEnabled == true)
                            {
                                paused = await s.TryStopAsync();
                            }
                            else
                            {
                                paused = await s.TryPauseAsync();
                            }

                            if (paused)
                            {
                                _pausedSessions.Add(s);
                                string appId = s.SourceAppUserModelId ?? "";
                                if (!string.IsNullOrWhiteSpace(appId))
                                {
                                    _pausedSessionAppIds.Add(appId);
                                }
                                pausedAppNames.Add(!string.IsNullOrWhiteSpace(appId) ? appId : "Media Player");
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        EventBus.Publish(new LogMessageEvent("DEBUG", "MEDIA", $"Error pausing GSMTC session {s.SourceAppUserModelId}: {ex.Message}"));
                    }
                }

                if (_pausedSessions.Count > 0 || _pausedSessionAppIds.Count > 0)
                {
                    _wasMediaPausedByCall = true;
                    EventBus.Publish(new LogMessageEvent("INFO", "MEDIA", $"[✓] Paused media playback for: {string.Join(", ", pausedAppNames)} during call."));
                }
                else
                {
                    _wasMediaPausedByCall = false;
                    EventBus.Publish(new LogMessageEvent("DEBUG", "MEDIA", "No media was actively playing before the call."));
                }
            }
            catch (Exception ex)
            {
                EventBus.Publish(new LogMessageEvent("DEBUG", "MEDIA", $"GSMTC Pause error: {ex.Message}"));
            }
            finally
            {
                _mediaLock.Release();
            }
        }

        private async Task ResumeMediaAsync()
        {
            await _mediaLock.WaitAsync();
            try
            {
                // Only resume if media was ACTUALLY playing before the call and paused by us.
                // Do not resume or simulate play keys if media was already stopped/paused before the call.
                if (!_wasMediaPausedByCall || (_pausedSessions.Count == 0 && _pausedSessionAppIds.Count == 0))
                {
                    EventBus.Publish(new LogMessageEvent("DEBUG", "MEDIA", "Media was not playing before call; skipping resume."));
                    return;
                }

                var sessionManager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
                var freshSessions = sessionManager?.GetSessions()?.ToList() ?? new List<GlobalSystemMediaTransportControlsSession>();
                var freshCurrent = sessionManager?.GetCurrentSession();
                if (freshCurrent != null && !freshSessions.Any(s => s.SourceAppUserModelId == freshCurrent.SourceAppUserModelId))
                {
                    freshSessions.Add(freshCurrent);
                }

                var resumedAppNames = new List<string>();
                var handledAppIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                // 1. Resume stored session references
                foreach (var s in _pausedSessions)
                {
                    try
                    {
                        var playbackInfo = s.GetPlaybackInfo();
                        if (playbackInfo != null && playbackInfo.PlaybackStatus != GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing)
                        {
                            bool success = await s.TryPlayAsync();
                            if (success)
                            {
                                string appId = s.SourceAppUserModelId ?? "";
                                if (!string.IsNullOrWhiteSpace(appId))
                                {
                                    handledAppIds.Add(appId);
                                }
                                resumedAppNames.Add(!string.IsNullOrWhiteSpace(appId) ? appId : "Media Player");
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        EventBus.Publish(new LogMessageEvent("DEBUG", "MEDIA", $"GSMTC Resume error on session reference: {ex.Message}"));
                    }
                }

                // 2. Re-query fresh sessions for any app IDs that weren't resumed yet
                foreach (var s in freshSessions)
                {
                    try
                    {
                        string appId = s.SourceAppUserModelId ?? "";
                        if (!string.IsNullOrWhiteSpace(appId) && _pausedSessionAppIds.Contains(appId) && !handledAppIds.Contains(appId))
                        {
                            var playbackInfo = s.GetPlaybackInfo();
                            if (playbackInfo != null && playbackInfo.PlaybackStatus != GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing)
                            {
                                bool success = await s.TryPlayAsync();
                                if (success)
                                {
                                    handledAppIds.Add(appId);
                                    resumedAppNames.Add(appId);
                                }
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        EventBus.Publish(new LogMessageEvent("DEBUG", "MEDIA", $"GSMTC Resume error on fresh session {s.SourceAppUserModelId}: {ex.Message}"));
                    }
                }

                if (resumedAppNames.Count > 0)
                {
                    EventBus.Publish(new LogMessageEvent("INFO", "MEDIA", $"[✓] Resumed media playback for: {string.Join(", ", resumedAppNames)} after call."));
                }
            }
            catch (Exception ex)
            {
                EventBus.Publish(new LogMessageEvent("DEBUG", "MEDIA", $"GSMTC Resume error: {ex.Message}"));
            }
            finally
            {
                _wasMediaPausedByCall = false;
                _pausedSessions.Clear();
                _pausedSessionAppIds.Clear();
                _mediaLock.Release();
            }
        }

        public void Dispose()
        {
            if (_wasMediaPausedByCall)
            {
                _ = ResumeMediaAsync();
            }
            _mediaLock.Dispose();
        }
    }
}
