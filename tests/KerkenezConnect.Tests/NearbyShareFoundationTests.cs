using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.NetworkInformation;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using KerkenezConnect.Models;
using KerkenezConnect.Network;
using KerkenezConnect.Services;
using KerkenezConnect.Services.NearbyShare;
using KerkenezConnect.UI;
using Xunit;

namespace KerkenezConnect.Tests
{
    public sealed class NearbyShareFoundationTests
    {
        private sealed class MockNearbyShareProvider : INearbyShareProvider
        {
            private readonly List<NearbyPeerDto> _peers = new();

            public string ProtocolId { get; }
            public string DisplayName { get; }
            public bool SupportsFolders => true;
            public bool SupportsText => true;
            public bool SupportsVisibilityTimer { get; }

            public bool IsRunning { get; private set; }
            public NearbyVisibilityMode VisibilityMode { get; private set; } = NearbyVisibilityMode.Off;
            public DateTimeOffset? VisibilityExpiresAtUtc { get; private set; }
            public int ActivePort { get; private set; }
            public string? LastError { get; private set; }

            public int StartCount { get; private set; }
            public int StopCount { get; private set; }
            public int ScanCount { get; private set; }
            public List<(string PeerId, List<string> Paths)> SentFiles { get; } = new();
            public List<(string PeerId, string Text)> SentTexts { get; } = new();
            public List<(string TransferId, bool Accept, string? Pin)> Responses { get; } = new();
            public List<string> Cancellations { get; } = new();

            public event Action<string>? PeersChanged;
            public event Action<NearbyTransferDto>? TransferUpdated;
            public event Action<NearbyTransferDto>? IncomingTransferRequested;
            public event Action<string>? StateChanged;

            public MockNearbyShareProvider(string protocolId = "mock", string displayName = "MockShare", bool supportsVisibilityTimer = true)
            {
                ProtocolId = protocolId;
                DisplayName = displayName;
                SupportsVisibilityTimer = supportsVisibilityTimer;
            }

            public Task StartAsync(NearbyVisibilityMode mode, CancellationToken ct = default)
            {
                StartCount++;
                IsRunning = true;
                VisibilityMode = mode;
                ActivePort = 55000;
                VisibilityExpiresAtUtc = mode == NearbyVisibilityMode.Everyone10Min
                    ? DateTimeOffset.UtcNow.AddMinutes(10)
                    : null;
                StateChanged?.Invoke(ProtocolId);
                return Task.CompletedTask;
            }

            public Task StopAsync()
            {
                StopCount++;
                IsRunning = false;
                VisibilityMode = NearbyVisibilityMode.Off;
                VisibilityExpiresAtUtc = null;
                ActivePort = 0;
                _peers.Clear();
                StateChanged?.Invoke(ProtocolId);
                PeersChanged?.Invoke(ProtocolId);
                return Task.CompletedTask;
            }

            public Task TriggerDiscoveryScanAsync(CancellationToken ct = default)
            {
                ScanCount++;
                _peers.Clear();
                _peers.Add(new NearbyPeerDto
                {
                    PeerId = "peer-1",
                    ProtocolId = ProtocolId,
                    DisplayName = "Test Phone",
                    DeviceType = "phone",
                    IpAddress = "192.168.1.50",
                    Port = 53317,
                    LastSeenUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    SupportsFolders = true
                });
                PeersChanged?.Invoke(ProtocolId);
                return Task.CompletedTask;
            }

            public IReadOnlyList<NearbyPeerDto> GetPeers() => _peers.ToList();

            public Task<string> SendFilesAsync(string peerId, IReadOnlyList<string> paths, CancellationToken ct = default)
            {
                string id = $"tx-{Guid.NewGuid():N}";
                SentFiles.Add((peerId, paths.ToList()));
                TransferUpdated?.Invoke(new NearbyTransferDto
                {
                    TransferId = id,
                    ProtocolId = ProtocolId,
                    PeerId = peerId,
                    PeerName = "Test Phone",
                    Direction = NearbyTransferDirection.Send,
                    Status = NearbyTransferStatus.Transferring,
                    FileNames = paths.Select(Path.GetFileName).Where(n => n != null).Cast<string>().ToList(),
                    TotalBytes = 1024,
                    TransferredBytes = 256,
                    UpdatedAtUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                });
                return Task.FromResult(id);
            }

            public Task<string> SendTextAsync(string peerId, string text, CancellationToken ct = default)
            {
                string id = $"tx-{Guid.NewGuid():N}";
                SentTexts.Add((peerId, text));
                TransferUpdated?.Invoke(new NearbyTransferDto
                {
                    TransferId = id,
                    ProtocolId = ProtocolId,
                    PeerId = peerId,
                    PeerName = "Test Phone",
                    Direction = NearbyTransferDirection.Send,
                    Status = NearbyTransferStatus.Completed,
                    TextPreview = text,
                    UpdatedAtUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                });
                return Task.FromResult(id);
            }

            public Task RespondToIncomingAsync(string transferId, bool accept, string? pin = null)
            {
                Responses.Add((transferId, accept, pin));
                TransferUpdated?.Invoke(new NearbyTransferDto
                {
                    TransferId = transferId,
                    ProtocolId = ProtocolId,
                    PeerId = "peer-1",
                    PeerName = "Test Phone",
                    Direction = NearbyTransferDirection.Receive,
                    Status = accept ? NearbyTransferStatus.Completed : NearbyTransferStatus.Declined,
                    UpdatedAtUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                });
                return Task.CompletedTask;
            }

            public Task CancelTransferAsync(string transferId)
            {
                Cancellations.Add(transferId);
                TransferUpdated?.Invoke(new NearbyTransferDto
                {
                    TransferId = transferId,
                    ProtocolId = ProtocolId,
                    PeerId = "peer-1",
                    PeerName = "Test Phone",
                    Direction = NearbyTransferDirection.Send,
                    Status = NearbyTransferStatus.Cancelled,
                    UpdatedAtUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                });
                return Task.CompletedTask;
            }

            public void EmitTransfer(NearbyTransferDto dto) => TransferUpdated?.Invoke(dto);
            public void EmitIncoming(NearbyTransferDto dto) => IncomingTransferRequested?.Invoke(dto);
        }

        [Fact]
        public void JsonSourceGen_RoundTripsNearbyModels_AndOmitsNullLists()
        {
            var emptyState = new DaemonRuntimeState
            {
                DaemonPid = 123,
                UpdatedAtUnixMs = 1000
            };

            string emptyJson = JsonSerializer.Serialize(emptyState, ConnectJsonContext.Default.DaemonRuntimeState);
            Assert.DoesNotContain("nearbyProviders", emptyJson);
            Assert.DoesNotContain("nearbyPeers", emptyJson);
            Assert.DoesNotContain("nearbyTransfers", emptyJson);

            var settings = AppSettings.CreateDefault();
            Assert.False(settings.QuickShareStartEnabled);
            Assert.False(settings.LocalSendStartEnabled);
            Assert.Equal("quickshare", settings.DefaultNearbyProtocol);
            Assert.Equal(53318, settings.QuickSharePort);
            Assert.Equal(53317, settings.LocalSendPort);
            Assert.Equal(settings.IncomingFilesPath, settings.GetEffectiveNearbyIncomingPath());
            settings.NearbyIncomingFilesPath = @"C:\CustomDownloads";
            Assert.Equal(@"C:\CustomDownloads", settings.GetEffectiveNearbyIncomingPath());

            string settingsJson = JsonSerializer.Serialize(settings, ConnectJsonContext.Default.AppSettings);
            var roundTrippedSettings = JsonSerializer.Deserialize(settingsJson, ConnectJsonContext.Default.AppSettings);
            Assert.NotNull(roundTrippedSettings);
            Assert.Equal(@"C:\CustomDownloads", roundTrippedSettings!.NearbyIncomingFilesPath);
            Assert.Equal(53317, roundTrippedSettings.LocalSendPort);

            var fullState = new DaemonRuntimeState
            {
                DaemonPid = 456,
                NearbyProviders = new List<NearbyProviderStatusDto>
                {
                    new()
                    {
                        ProtocolId = "localsend",
                        DisplayName = "LocalSend",
                        IsRunning = true,
                        VisibilityMode = NearbyVisibilityMode.AlwaysEveryone,
                        ActivePort = 53317,
                        SupportsFolders = true,
                        SupportsText = true
                    }
                },
                NearbyPeers = new List<NearbyPeerDto>
                {
                    new()
                    {
                        PeerId = "p1",
                        ProtocolId = "localsend",
                        DisplayName = "Phone",
                        IpAddress = "192.168.1.20",
                        Port = 53317
                    }
                },
                NearbyTransfers = new List<NearbyTransferDto>
                {
                    new()
                    {
                        TransferId = "t1",
                        ProtocolId = "localsend",
                        PeerId = "p1",
                        PeerName = "Phone",
                        Direction = NearbyTransferDirection.Receive,
                        Status = NearbyTransferStatus.PendingApproval,
                        FileNames = new List<string> { "hello.txt" },
                        VerificationPin = "4821",
                        RequiresPinInput = false
                    }
                }
            };

            string fullJson = JsonSerializer.Serialize(fullState, ConnectJsonContext.Default.DaemonRuntimeState);
            var parsed = JsonSerializer.Deserialize(fullJson, ConnectJsonContext.Default.DaemonRuntimeState);
            Assert.NotNull(parsed);
            Assert.Single(parsed!.NearbyProviders!);
            Assert.Equal(NearbyVisibilityMode.AlwaysEveryone, parsed.NearbyProviders![0].VisibilityMode);
            Assert.Equal(NearbyTransferStatus.PendingApproval, parsed.NearbyTransfers![0].Status);
            Assert.Equal("4821", parsed.NearbyTransfers[0].VerificationPin);

            var cmd = new DaemonIpcCommand
            {
                Command = "nearby_respond_transfer",
                ProtocolId = "localsend",
                Mode = "Everyone10Min",
                ExtraId = "t1",
                Accepted = true,
                Pin = "1234"
            };
            string cmdJson = JsonSerializer.Serialize(cmd, ConnectJsonContext.Default.DaemonIpcCommand);
            var parsedCmd = JsonSerializer.Deserialize(cmdJson, ConnectJsonContext.Default.DaemonIpcCommand);
            Assert.NotNull(parsedCmd);
            Assert.Equal("nearby_respond_transfer", parsedCmd!.Command);
            Assert.Equal("1234", parsedCmd.Pin);
            Assert.True(parsedCmd.Accepted);
        }

        [Fact]
        public async Task NearbyShareManager_EnforcesAutoOffTimer_AndHistoryCap()
        {
            var config = new ConfigService();
            using var manager = new NearbyShareManager(config, isUiSubprocess: false, temporaryVisibilityDuration: TimeSpan.FromMilliseconds(150));
            var quick = new MockNearbyShareProvider("quickshare", "Quick Share", supportsVisibilityTimer: true);
            var local = new MockNearbyShareProvider("localsend", "LocalSend", supportsVisibilityTimer: false);
            manager.RegisterProvider(quick);
            manager.RegisterProvider(local);

            // Deterministic ordering
            var statuses = manager.GetProviderStatuses();
            Assert.Equal(new[] { "quickshare", "localsend" }, statuses.Select(s => s.ProtocolId));

            // Temporary visibility auto-off
            await manager.SetProviderModeAsync("quickshare", NearbyVisibilityMode.Everyone10Min);
            Assert.True(quick.IsRunning);

            await Task.Delay(400);
            Assert.False(quick.IsRunning);
            Assert.Equal(1, quick.StopCount);

            // Active transfer tracking + 50-item ring buffer cap
            for (int i = 0; i < 65; i++)
            {
                quick.EmitTransfer(new NearbyTransferDto
                {
                    TransferId = $"tx-{i}",
                    ProtocolId = "quickshare",
                    Direction = NearbyTransferDirection.Send,
                    Status = NearbyTransferStatus.Completed
                });
            }

            Assert.False(manager.HasActiveTransfers);
            var history = manager.GetTransfers();
            Assert.Equal(NearbyShareManager.MaxTransferHistory, history.Count);
            Assert.Equal("tx-64", history[0].TransferId);

            quick.EmitTransfer(new NearbyTransferDto
            {
                TransferId = "active-1",
                ProtocolId = "quickshare",
                Direction = NearbyTransferDirection.Receive,
                Status = NearbyTransferStatus.Transferring
            });
            Assert.True(manager.HasActiveTransfers);

            await manager.CancelTransferAsync("active-1");
            Assert.Contains("active-1", quick.Cancellations);
            Assert.False(manager.HasActiveTransfers);
        }

        [Fact]
        public async Task DaemonIpcService_RoutesNearbyCommandsOverNamedPipe()
        {
            string testPipe = $"KerkenezConnect_TestIPC_{Guid.NewGuid():N}";
            using var daemon = new ConnectDaemonService(isUiSubprocess: false);
            var mock = new MockNearbyShareProvider("mock", "Mock");
            daemon.NearbyShareManager.RegisterProvider(mock);

            DaemonIpcService.StartDaemonServerInternal(daemon, () => { }, testPipe);
            try
            {
                async Task<bool> SendCommandWithRetryAsync(DaemonIpcCommand cmd)
                {
                    for (int attempt = 0; attempt < 3; attempt++)
                    {
                        if (DaemonIpcService.SendCommandCore(cmd, 5000, testPipe))
                            return true;
                        await Task.Delay(100);
                    }
                    return false;
                }

                Assert.True(await SendCommandWithRetryAsync(new DaemonIpcCommand
                {
                    Command = "nearby_set_provider",
                    ProtocolId = "mock",
                    Mode = "AlwaysEveryone"
                }));
                await WaitUntilAsync(() => mock.IsRunning);

                Assert.True(await SendCommandWithRetryAsync(new DaemonIpcCommand
                {
                    Command = "nearby_scan",
                    ProtocolId = "mock"
                }));
                await WaitUntilAsync(() => mock.ScanCount > 0);

                Assert.True(await SendCommandWithRetryAsync(new DaemonIpcCommand
                {
                    Command = "nearby_send_files",
                    ProtocolId = "mock",
                    ExtraId = "peer-1",
                    FilePaths = new List<string> { @"C:\temp\a.txt" }
                }));
                await WaitUntilAsync(() => mock.SentFiles.Count > 0);

                mock.EmitIncoming(new NearbyTransferDto
                {
                    TransferId = "incoming-42",
                    ProtocolId = "mock",
                    PeerId = "peer-1",
                    Direction = NearbyTransferDirection.Receive,
                    Status = NearbyTransferStatus.PendingApproval
                });

                Assert.True(await SendCommandWithRetryAsync(new DaemonIpcCommand
                {
                    Command = "nearby_respond_transfer",
                    ExtraId = "incoming-42",
                    Accepted = true,
                    Pin = "9999"
                }));
                await WaitUntilAsync(() => mock.Responses.Count > 0);

                Assert.Equal("incoming-42", mock.Responses[0].TransferId);
                Assert.True(mock.Responses[0].Accept);
                Assert.Equal("9999", mock.Responses[0].Pin);
            }
            finally
            {
                DaemonIpcService.StopDaemonServer();
            }
        }

        [Fact]
        public void StagedNearbySend_AndUiRequestFile_RoundTrip()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "kc_test_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                string stagedFile = Path.Combine(tempDir, "staged_nearby_send.txt");
                var inputPaths = new[] { @"C:\Docs\report.pdf", @"C:\Photos\Trip" };
                DaemonIpcService.WriteStagedNearbySendPaths(inputPaths, stagedFile);
                Assert.True(File.Exists(stagedFile));

                var consumed = DaemonIpcService.ConsumeStagedNearbySendPaths(stagedFile);
                Assert.Equal(inputPaths, consumed);
                Assert.False(File.Exists(stagedFile));

                string reqFile = Path.Combine(tempDir, "ui_request.txt");
                File.WriteAllText(reqFile, "nearby-send");
                SidebarTab? tab = null;
                string? dev = null, pair = null, nearbyTx = null;
                bool nearbySend = false;
                UiSubprocessHost.ConsumeUiRequestFile(ref tab, ref dev, ref pair, ref nearbySend, ref nearbyTx, reqFile);
                Assert.True(nearbySend);
                Assert.False(File.Exists(reqFile));

                File.WriteAllText(reqFile, "nearby-transfer:tx-77");
                nearbySend = false;
                UiSubprocessHost.ConsumeUiRequestFile(ref tab, ref dev, ref pair, ref nearbySend, ref nearbyTx, reqFile);
                Assert.Equal("tx-77", nearbyTx);

                File.WriteAllText(reqFile, "tab:QuickShare");
                UiSubprocessHost.ConsumeUiRequestFile(ref tab, ref dev, ref pair, ref nearbySend, ref nearbyTx, reqFile);
                Assert.Equal(SidebarTab.QuickShare, tab);
            }
            finally
            {
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }

        [Theory]
        [InlineData("vEthernet (WSL)", "Hyper-V Virtual Ethernet Adapter", NetworkInterfaceType.Ethernet, true)]
        [InlineData("vEthernet (Default Switch)", "Hyper-V Virtual Ethernet Adapter", NetworkInterfaceType.Ethernet, true)]
        [InlineData("DockerNAT", "Docker Virtual Adapter", NetworkInterfaceType.Ethernet, true)]
        [InlineData("Tailscale", "Tailscale Tunnel", NetworkInterfaceType.Tunnel, true)]
        [InlineData("wg0", "WireGuard Tunnel", NetworkInterfaceType.Unknown, true)]
        [InlineData("Ethernet", "Intel(R) Ethernet Controller I225-V", NetworkInterfaceType.Ethernet, false)]
        [InlineData("Wi-Fi", "Intel(R) Wi-Fi 6E AX211 160MHz", NetworkInterfaceType.Wireless80211, false)]
        public void IsVirtualOrVpnInterface_ClassifiesAdaptersCorrectly(string name, string desc, NetworkInterfaceType type, bool expectedVirtual)
        {
            Assert.Equal(expectedVirtual, UdpDiscoveryService.IsVirtualOrVpnInterface(name, desc, type));
        }

        private static async Task WaitUntilAsync(Func<bool> predicate, int timeoutMs = 2500)
        {
            var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            while (DateTime.UtcNow < deadline)
            {
                if (predicate()) return;
                await Task.Delay(25);
            }
            Assert.True(predicate(), "Timed out waiting for expected condition.");
        }
    }
}
