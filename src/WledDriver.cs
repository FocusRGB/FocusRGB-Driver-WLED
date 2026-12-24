using System.Net;
using System.Net.Sockets;
using FocusRgb.Contracts;
using FocusRgb.PluginSdk;

namespace FocusRgb.Driver.Wled
{
    internal sealed class WledDriver(Discovery discovery,
        Func<ReadOnlyMemory<byte>, IPEndPoint, CancellationToken, ValueTask<int>> send)
        : IFocusRgbPlugin, IDisposable
    {
        private readonly CancellationTokenSource _stop = new();
        private readonly HashSet<string> _active = [];
        private readonly Dictionary<string, int> _misses = [];
        private volatile Dictionary<string, Strip> _devices = [];
        private IPluginHost _host = null!;
        private Task? _initialScan;
        private Task? _monitor;

        public static async Task Main()
        {
            using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false })
            {
                MaxResponseContentBufferSize = 64 * 1024
            };
            using var udp = new UdpClient();
            var settings = Settings.Load(Environment.GetEnvironmentVariable("FOCUSRGB_PLUGIN_DATA_DIRECTORY"));
            using var driver = new WledDriver(new Discovery(http, settings, Discovery.BrowseAsync), udp.SendAsync);
            await PluginServer.RunAsync(driver, Console.In, Console.Out, Console.Error);
        }

        public void Connect(IPluginHost host) => _host = host;

        public Task<InitializeResult> InitializeAsync(InitializeParameters parameters, CancellationToken cancellationToken)
        {
            _initialScan ??= RefreshAsync(_stop.Token, notify: false);
            _monitor ??= MonitorAsync(_stop.Token);
            return Task.FromResult(new InitializeResult
            {
                PluginId = "driver-wled", PluginVersion = "0.1.1", ContractVersion = "1.8",
                Capabilities =
                [
                    new() { Id = DriverCapabilities.Devices, Support = "supported" },
                    new() { Id = DriverCapabilities.Frames, Support = "supported" },
                    new() { Id = DriverCapabilities.Status, Support = "supported" }
                ]
            });
        }

        private async Task MonitorAsync(CancellationToken token)
        {
            try
            {
                await _initialScan!;
                while (true)
                {
                    await Task.Delay(TimeSpan.FromSeconds(10), token);
                    await RefreshAsync(token);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                // Shutdown cancels discovery as well as the interval between scans.
            }
        }

        internal async Task RefreshAsync(CancellationToken token, bool notify = true)
        {
            var online = _devices.Values.Where(strip => strip.Endpoint != null);
            var (next, claims) = await discovery.ScanAsync(online.Select(s => s.Endpoint!.Address.ToString()), token);
            foreach (var old in online)
            {
                _misses.Remove(old.Id, out var misses);
                if (misses < 2 && next.Count < 64 && !next.ContainsKey(old.Id)
                    && !claims[old.Endpoint!.Address].Any(id => id != old.Id))
                {
                    _misses[old.Id] = misses + 1;
                    next.Add(old.Id, old);
                }
            }
            foreach (var old in _devices.Values)
            {
                if (next.Count >= 64)
                {
                    break;
                }
                next.TryAdd(old.Id, old with { Endpoint = null });
            }
            if (next.Count == _devices.Count && next.Values.All(item => _devices.GetValueOrDefault(item.Id) == item))
            {
                return;
            }
            _devices = next;
            if (notify)
            {
                await _host.NotifyDriverStatusChangedAsync(token);
            }
        }

        public async Task<DriverDevicesListResult> ListDriverDevicesAsync(CancellationToken cancellationToken)
        {
            await _initialScan!.WaitAsync(cancellationToken);
            return new DriverDevicesListResult
            {
                Devices = _devices.Values.Select(strip => new DriverDevice
                {
                    DeviceId = strip.Id, PhysicalId = strip.Id, DisplayName = strip.Name,
                    Online = strip.Endpoint != null,
                    Zones = strip.Sections.Select(s => new DriverZone { ZoneId = s.Id, LedCount = s.Count }).ToArray()
                }).ToArray()
            };
        }

        public async Task<DriverFrameResult> WriteDriverFrameAsync(DriverFrameParameters parameters,
            CancellationToken cancellationToken)
        {
            var devices = _devices;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(100);
            var results = await Task.WhenAll(parameters.Devices.Select(async device =>
            {
                var strip = devices.GetValueOrDefault(device.DeviceId);
                var outcome = "rejected";
                if (strip != null && Assemble(strip, device) is { } rgb)
                {
                    outcome = strip.Endpoint == null ? "offline"
                        : await StreamAsync(strip.Endpoint, rgb, timeout.Token);
                }
                return new DriverFrameOutcome { DeviceId = device.DeviceId, Outcome = outcome };
            }));
            foreach (var result in results)
            {
                if (result.Outcome == "accepted")
                {
                    _active.Add(result.DeviceId);
                }
            }
            cancellationToken.ThrowIfCancellationRequested();
            return new DriverFrameResult { Outcomes = results };
        }

        private static byte[]? Assemble(Strip strip, DriverFrameDevice device)
        {
            if (device.Zones.Count == 0 || device.Zones.Count > strip.Sections.Length)
            {
                return null;
            }
            var rgb = new byte[strip.Count * 3];
            var seen = new HashSet<string>();
            foreach (var zone in device.Zones)
            {
                if (!strip.ById.TryGetValue(zone.ZoneId, out var section) || !seen.Add(zone.ZoneId)
                    || zone.Rgb.Length != section.Count * 4
                    || !Convert.TryFromBase64String(zone.Rgb, rgb.AsSpan(section.Start * 3, section.Count * 3),
                        out var written) || written != section.Count * 3)
                {
                    return null;
                }
            }
            return rgb;
        }

        private async Task<string> StreamAsync(IPEndPoint endpoint, byte[] rgb, CancellationToken token)
        {
            var packet = new byte[4 + Math.Min(rgb.Length, 489 * 3)];
            packet[0] = 4;
            packet[1] = 2;
            try
            {
                for (var start = 0; start < rgb.Length / 3; start += 489)
                {
                    token.ThrowIfCancellationRequested();
                    packet[2] = (byte)(start >> 8);
                    packet[3] = (byte)start;
                    var size = Math.Min(489 * 3, rgb.Length - start * 3);
                    rgb.AsSpan(start * 3, size).CopyTo(packet.AsSpan(4));
                    await send(packet.AsMemory(0, 4 + size), endpoint, token);
                }
                return "accepted";
            }
            catch (SocketException)
            {
                return "offline";
            }
            catch (OperationCanceledException)
            {
                return "unavailable";
            }
        }

        public Task<DriverReleaseResult> ReleaseDriverAsync(DriverReleaseParameters parameters,
            CancellationToken cancellationToken)
        {
            // The SDK serializes release behind writes. No datagrams are queued beyond a frame call.
            return Task.FromResult(new DriverReleaseResult
            {
                Outcomes = parameters.DeviceIds.Select(id => new DriverReleaseOutcome
                {
                    DeviceId = id, Outcome = _active.Remove(id) ? "released" : "nothing-to-release"
                }).ToArray()
            });
        }

        public Task<PluginStatusResult> GetStatusAsync(CancellationToken cancellationToken) =>
            Task.FromResult(new PluginStatusResult { Availability = "available" });

        public Task<PluginCatalogResult> ListCatalogAsync(CatalogListParameters parameters,
            CancellationToken cancellationToken) => Task.FromResult(new PluginCatalogResult { Support = "unsupported" });

        public Task<BindingApplyResult> ApplyBindingAsync(BindingApplyParameters parameters,
            CancellationToken cancellationToken) => Task.FromResult(new BindingApplyResult { Outcome = "unsupported" });

        public Task<BindingReleaseResult> ReleaseBindingAsync(BindingReleaseParameters parameters,
            CancellationToken cancellationToken) => Task.FromResult(new BindingReleaseResult { Outcome = "nothing-to-release" });

        public Task ShutdownAsync(CancellationToken cancellationToken)
        {
            _stop.Cancel();
            return _monitor?.WaitAsync(cancellationToken) ?? Task.CompletedTask;
        }

        public void Dispose()
        {
            _stop.Cancel();
            _stop.Dispose();
        }
    }
}
