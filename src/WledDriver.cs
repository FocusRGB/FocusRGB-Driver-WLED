using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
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
        private Dictionary<string, Controller> _controllers = [];
        private volatile Dictionary<string, Target> _devices = [];
        private IPluginHost _host = null!;
        private Task? _initialScan;
        private Task? _monitor;

        private sealed record Controller(Strip Strip, byte[] Rgb, byte[] Pending)
        {
            public bool Stage(Section section, DriverFrameDevice device)
            {
                if (device.Zones is not [{ ZoneId: "main" } zone] || zone.Rgb.Length != section.Count * 4)
                {
                    return false;
                }
                var slice = Pending.AsSpan(section.Start * 3, section.Count * 3);
                if (Convert.TryFromBase64String(zone.Rgb, slice, out var written) && written == slice.Length)
                {
                    return true;
                }
                // Failed decoding can leave a partially written prefix.
                Rgb.AsSpan(section.Start * 3, slice.Length).CopyTo(slice);
                return false;
            }
        }

        private sealed record Target(Controller Controller, Section Section, DriverDevice Device);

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
            var online = _controllers.Values.Select(c => c.Strip).Where(strip => strip.Endpoint != null);
            var (next, claims) = await discovery.ScanAsync(online.Select(s => s.Endpoint!.Address.ToString()), token);
            foreach (var old in online)
            {
                _misses.Remove(old.Id, out var misses);
                if (misses < 2 && !next.ContainsKey(old.Id)
                    && !claims[old.Endpoint!.Address].Any(id => id != old.Id))
                {
                    _misses[old.Id] = misses + 1;
                    next.Add(old.Id, old);
                }
            }
            foreach (var old in _controllers.Values)
            {
                next.TryAdd(old.Strip.Id, old.Strip with { Endpoint = null });
            }
            var admitted = new Dictionary<string, Controller>();
            var remaining = 64;
            foreach (var strip in next.Values.OrderBy(s => s.Endpoint == null).ThenBy(s => s.Id, StringComparer.Ordinal))
            {
                if (strip.Sections.Length > remaining)
                {
                    Console.Error.WriteLine($"Skipping {strip.Id}. All sections must fit within 64 devices.");
                    _misses.Remove(strip.Id);
                    continue;
                }
                remaining -= strip.Sections.Length;
                var old = _controllers.GetValueOrDefault(strip.Id);
                var sameLayout = old != null && old.Strip.Count == strip.Count
                    && old.Strip.Sections.SequenceEqual(strip.Sections);
                admitted[strip.Id] = sameLayout ? old! with { Strip = strip }
                    : new Controller(strip, new byte[strip.Count * 3], new byte[strip.Count * 3]);
            }
            if (admitted.Count == _controllers.Count
                && admitted.All(pair => _controllers.GetValueOrDefault(pair.Key) == pair.Value))
            {
                return;
            }

            var devices = new Dictionary<string, Target>();
            foreach (var controller in admitted.Values)
            {
                foreach (var section in controller.Strip.Sections)
                {
                    var device = Describe(controller.Strip, section);
                    devices.Add(device.DeviceId, new Target(controller, section, device));
                }
            }
            _controllers = admitted;
            _devices = devices;
            if (notify)
            {
                await _host.NotifyDriverStatusChangedAsync(token);
            }
        }

        private static DriverDevice Describe(Strip strip, Section section)
        {
            var id = strip.Id;
            var physical = id;
            var suffix = "";
            if (!section.IsFallback)
            {
                var key = section.Id;
                var normalized = key.ToLowerInvariant().Replace(':', '-');
                var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.ASCII.GetBytes(key)));
                if (normalized != key)
                {
                    normalized = normalized[..Math.Min(normalized.Length, 45)] + "-" + hash;
                }
                physical = $"wled:{strip.Id[4..]}.{normalized}";
                id += ":" + key;
                if (id.Length > 64)
                {
                    // A literal 47-character key can itself look like a shortened ID.
                    var shortKey = key[..30] + "-" + hash[..16];
                    for (var n = 1; strip.Sections.Any(s => s.Id == shortKey); n++)
                    {
                        shortKey = $"{key[..27]}-{n}-{hash[..16]}";
                    }
                    id = strip.Id + ":" + shortKey;
                }
                suffix = " - " + key;
            }
            var length = Math.Min(strip.Name.Length, 128 - suffix.Length);
            if (char.IsHighSurrogate(strip.Name[length - 1]))
            {
                length--;
            }
            return new DriverDevice
            {
                DeviceId = id, PhysicalId = physical, DisplayName = strip.Name[..length] + suffix,
                Online = strip.Endpoint != null,
                Zones = [new DriverZone { ZoneId = "main", LedCount = section.Count }]
            };
        }

        public async Task<DriverDevicesListResult> ListDriverDevicesAsync(CancellationToken cancellationToken)
        {
            await _initialScan!.WaitAsync(cancellationToken);
            return new DriverDevicesListResult { Devices = _devices.Values.Select(t => t.Device).ToArray() };
        }

        public async Task<DriverFrameResult> WriteDriverFrameAsync(DriverFrameParameters parameters,
            CancellationToken cancellationToken)
        {
            var devices = _devices;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(100);
            var results = new DriverFrameOutcome[parameters.Devices.Count];
            var batches = new Dictionary<Controller, List<int>>();
            foreach (var (index, device) in parameters.Devices.Index())
            {
                if (devices.TryGetValue(device.DeviceId, out var target) && target.Controller.Stage(target.Section, device))
                {
                    if (!batches.TryGetValue(target.Controller, out var indices))
                    {
                        batches[target.Controller] = indices = [];
                    }
                    indices.Add(index);
                }
                else
                {
                    results[index] = new DriverFrameOutcome { DeviceId = device.DeviceId, Outcome = "rejected" };
                }
            }

            await Task.WhenAll(batches.Select(async batch =>
            {
                var (controller, indices) = batch;
                var outcome = controller.Strip.Endpoint is { } endpoint
                    ? await StreamAsync(endpoint, controller.Pending, timeout.Token) : "offline";
                // Keep both buffers in sync. Failed writes must never appear in a later sibling frame.
                foreach (var index in indices)
                {
                    var id = parameters.Devices[index].DeviceId;
                    var section = devices[id].Section;
                    var offset = section.Start * 3;
                    var size = section.Count * 3;
                    var current = controller.Rgb.AsSpan(offset, size);
                    var pending = controller.Pending.AsSpan(offset, size);
                    if (outcome == "accepted")
                    {
                        pending.CopyTo(current);
                    }
                    else
                    {
                        current.CopyTo(pending);
                    }
                    results[index] = new DriverFrameOutcome { DeviceId = id, Outcome = outcome };
                }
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
            var devices = _devices;
            foreach (var id in parameters.DeviceIds)
            {
                if (devices.TryGetValue(id, out var target))
                {
                    Array.Clear(target.Controller.Rgb, target.Section.Start * 3, target.Section.Count * 3);
                    Array.Clear(target.Controller.Pending, target.Section.Start * 3, target.Section.Count * 3);
                }
            }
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
