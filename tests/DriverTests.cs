using System.Net;
using System.Text.Json;
using FocusRgb.PluginSdk;
using FocusRgb.Contracts;
using Xunit;

namespace FocusRgb.Driver.Wled.Tests
{
    public sealed class DriverTests : IDisposable
    {
        private const string Desk = "mac:001122aabbcc";
        private const string Other = "mac:001122aabbdd";
        private readonly FakeHttp _network = new();
        private readonly FakeHost _host = new();
        private readonly HttpClient _http;
        private readonly List<(IPEndPoint Target, byte[] Data)> _sent = [];
        private WledDriver _driver = null!;
        private static CancellationToken Token => TestContext.Current.CancellationToken;

        public DriverTests()
        {
            _http = new HttpClient(_network);
        }

        private async ValueTask<int> SendAsync(ReadOnlyMemory<byte> packet, IPEndPoint target, CancellationToken token)
        {
            if (_network.Slow == target.Address.ToString())
            {
                await Task.Delay(Timeout.Infinite, token);
            }
            _sent.Add((target, packet.ToArray()));
            return packet.Length;
        }

        private async Task<IReadOnlyList<DriverDevice>> StartAsync(Settings? settings = null)
        {
            var discovery = new Discovery(_http, settings ?? new Settings(), _network.BrowseAsync);
            _driver = new WledDriver(discovery, SendAsync);
            _driver.Connect(_host);
            var init = await _driver.InitializeAsync(new InitializeParameters
            {
                ContractVersion = "1.8", Host = new() { Name = "test", Version = "1.0.0" }
            }, Token);
            Assert.Equal("1.8", init.ContractVersion);
            Assert.Equal("driver-wled", init.PluginId);
            Assert.Equal("0.1.1", init.PluginVersion);
            Assert.Equal(["driver.devices", "driver.frames", "driver.status"], init.Capabilities.Select(c => c.Id));
            return (await _driver.ListDriverDevicesAsync(Token)).Devices;
        }

        private Task<DriverFrameResult> FrameAsync(byte[] pixels, params string[] ids) =>
            _driver.WriteDriverFrameAsync(new DriverFrameParameters
            {
                Sequence = 1,
                Devices = ids.Select(id => new DriverFrameDevice
                {
                    DeviceId = id,
                    Zones = [new DriverFrameZone { ZoneId = "main", Rgb = Convert.ToBase64String(pixels) }]
                }).ToArray()
            }, Token);

        [Fact]
        public async Task Discovery_DeduplicatesMulticast_WhenAddressesOverlap()
        {
            _network.Multicast = ["192.168.1.1", "192.168.1.1", "192.168.1.3", "8.8.8.8"];
            _network.Info["192.168.1.3"] = """{"name":"Bed","mac":"001122aabbdd","leds":{"count":1},"udpport":3000}""";
            var devices = await StartAsync();
            Assert.Equal("_wled._tcp.local.", _network.Service);
            Assert.Equal(2, _network.Probes.Count);
            Assert.Equal([Desk, Other], devices.Select(d => d.PhysicalId));
            Assert.Equal("Desk", devices[0].DisplayName);
            Assert.Equal("main", Assert.Single(devices[0].Zones).ZoneId);
            Assert.Equal(1, devices[0].Zones[0].LedCount);
            await FrameAsync([1, 2, 3], Desk, Other);
            Assert.Equal([21324, 3000], _sent.Select(p => p.Target.Port));
        }

        [Fact]
        public async Task Discovery_BlocksAmbiguousOutput_WhenTwoAddressesClaimOneMac()
        {
            _network.Info["192.168.1.2"] = _network.Info["192.168.1.1"];
            Assert.False(Assert.Single(await StartAsync()).Online);
            Assert.Equal("offline", Assert.Single((await FrameAsync([0, 0, 0], Desk)).Outcomes).Outcome);
            Assert.Empty(_sent);
        }

        [Fact]
        public async Task Discovery_ReprobesKnownIp_WhenMulticastIsEmpty()
        {
            _network.Multicast = ["192.168.1.1"];
            await StartAsync(new Settings());
            _network.Multicast = [];
            _network.Probes.Clear();
            await _driver.RefreshAsync(Token);
            Assert.Equal("192.168.1.1", Assert.Single(_network.Probes).Host);
            Assert.Equal(0, _host.Changes);
        }

        [Fact]
        public async Task Discovery_PrioritizesKnownIps_WhenMulticastExceedsCap()
        {
            _network.Multicast = ["192.168.1.1"];
            await StartAsync();
            _network.Probes.Clear();
            _network.Multicast = Enumerable.Range(2, 70).Select(i => $"192.168.1.{i}").ToArray();
            await _driver.RefreshAsync(Token);
            Assert.Equal(["192.168.1.1", .. _network.Multicast.Order(StringComparer.Ordinal).Take(63)],
                _network.Probes.Select(p => p.Host));
        }

        [Fact]
        public async Task Discovery_ResetsMissesIndependently_WhenOneDeviceRecovers()
        {
            _network.Info["192.168.1.2"] = """{"mac":"001122aabbdd","leds":{"count":1}}""";
            await StartAsync();
            var info = _network.Info["192.168.1.1"];
            _network.Info.Clear();
            await _driver.RefreshAsync(Token);
            await _driver.RefreshAsync(Token);
            _network.Info["192.168.1.1"] = info;
            await _driver.RefreshAsync(Token);
            _network.Info.Clear();
            await _driver.RefreshAsync(Token);
            await _driver.RefreshAsync(Token);
            var frame = await FrameAsync([1, 2, 3], Desk, Other);
            Assert.Equal(["accepted", "offline"], frame.Outcomes.Select(o => o.Outcome));
            Assert.Equal(1, _host.Changes);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task Discovery_DropsOldEndpointImmediately_WhenIpReportsAnotherMac(bool duplicate)
        {
            await StartAsync();
            _network.Info["192.168.1.1"] = """{"mac":"001122aabbdd","leds":{"count":1},"udpport":3000}""";
            if (duplicate)
            {
                _network.Info["192.168.1.2"] = _network.Info["192.168.1.1"];
            }
            await _driver.RefreshAsync(Token);
            Assert.Equal("offline", Assert.Single((await FrameAsync([1, 2, 3], Desk)).Outcomes).Outcome);
            Assert.Empty(_sent);
        }

        [Fact]
        public async Task Discovery_RetiresOldEndpoint_WhenAliasesReturnConflictingMacs()
        {
            await StartAsync();
            _network.Multicast = ["0xc0a80101"]; // Same IPv4 address without a DNS lookup.
            _network.SecondReply = """{"mac":"001122aabbdd","leds":{"count":1}}""";
            _network.Probes.Clear();
            await _driver.RefreshAsync(Token);
            Assert.Equal(2, _network.Probes.Count);
            Assert.Equal("offline", Assert.Single((await FrameAsync([1, 2, 3], Desk)).Outcomes).Outcome);
            Assert.Empty(_sent);
        }

        [Fact]
        public async Task Discovery_RetiresReassignedIp_WhenReplacementReportsInvalidLedCount()
        {
            await StartAsync();
            _network.Info["192.168.1.1"] = """{"mac":"001122aabbdd","leds":{"count":0}}""";
            await _driver.RefreshAsync(Token);
            Assert.False(Assert.Single((await _driver.ListDriverDevicesAsync(Token)).Devices).Online);
        }

        [Fact]
        public async Task Discovery_StopsOutputImmediately_WhenOnlineMacBecomesAmbiguous()
        {
            await StartAsync();
            _network.Info["192.168.1.2"] = _network.Info["192.168.1.1"];
            await _driver.RefreshAsync(Token);
            Assert.False(Assert.Single((await _driver.ListDriverDevicesAsync(Token)).Devices).Online);
            Assert.Equal(1, _host.Changes);
        }

        [Fact]
        public async Task Discovery_PreservesIdentity_WhenDeviceGoesOfflineAndMoves()
        {
            var original = Assert.Single(await StartAsync());
            await _driver.RefreshAsync(Token);
            Assert.Equal(0, _host.Changes);
            var info = _network.Info["192.168.1.1"];
            _network.Info.Clear();
            for (var miss = 1; miss <= 2; miss++)
            {
                await _driver.RefreshAsync(Token);
                Assert.True(Assert.Single((await _driver.ListDriverDevicesAsync(Token)).Devices).Online);
                Assert.Equal(0, _host.Changes);
                Assert.Equal("accepted", Assert.Single((await FrameAsync([1, 2, 3], Desk)).Outcomes).Outcome);
                Assert.Equal("192.168.1.1", Assert.Single(_sent).Target.Address.ToString());
                _sent.Clear();
            }
            await _driver.RefreshAsync(Token);
            Assert.False(Assert.Single((await _driver.ListDriverDevicesAsync(Token)).Devices).Online);
            Assert.Equal(1, _host.Changes);
            Assert.Equal("offline", Assert.Single((await FrameAsync([1, 2, 3], Desk)).Outcomes).Outcome);
            Assert.Empty(_sent);
            _network.Info["192.168.1.2"] = info;
            await _driver.RefreshAsync(Token);
            Assert.Equal(2, _host.Changes);
            var moved = Assert.Single((await _driver.ListDriverDevicesAsync(Token)).Devices);
            Assert.Equal(original.DeviceId, moved.DeviceId);
            Assert.True(moved.Online);
            await FrameAsync([0, 0, 0], Desk);
            Assert.Equal("192.168.1.2", Assert.Single(_sent).Target.Address.ToString());
        }

        [Fact]
        public async Task Discovery_ReturnsHealthyDevice_WhenHttpPeerStalls()
        {
            _network.StallProbe = true;
            _network.ProbeDelay = 1500;
            Assert.Equal(Desk, Assert.Single(await StartAsync().WaitAsync(TimeSpan.FromSeconds(4), Token)).DeviceId);
            Assert.True(_network.ProbeCancelled);
        }

        [Theory]
        [InlineData("invalid")]
        [InlineData("""{"mac":"bad","leds":{"count":1}}""")]
        [InlineData("""{"mac":"001122aabbdd","leds":{"count":65537}}""")]
        [InlineData("""{"mac":"001122aabbdd","leds":{"count":1},"udpport":65536}""")]
        public async Task Discovery_KeepsHealthyTarget_WhenPeerReturnsBadInfo(string invalid)
        {
            _network.Info["192.168.1.2"] = invalid;
            Assert.Equal(Desk, Assert.Single(await StartAsync()).DeviceId);
        }

        [Fact]
        public async Task Frame_UsesIndexedPacketsWithTwoSecondExpiry_WhenStripExceeds489Leds()
        {
            _network.Info["192.168.1.1"] = """{"mac":"001122aabbcc","leds":{"count":490}}""";
            await StartAsync();
            var rgb = Enumerable.Range(0, 490 * 3).Select(i => (byte)i).ToArray();
            Assert.Equal("accepted", Assert.Single((await FrameAsync(rgb, Desk)).Outcomes).Outcome);
            Assert.Equal(2, _sent.Count);
            Assert.Equal<byte>([4, 2, 0, 0, .. rgb[..1467]], _sent[0].Data);
            Assert.Equal<byte>([4, 2, 1, 233, .. rgb[1467..]], _sent[1].Data);
        }

        [Fact]
        public async Task Release_LeavesNoPendingWrites_WhenOneTargetStalls()
        {
            _network.Slow = "192.168.1.1";
            _network.Info["192.168.1.2"] = """{"mac":"001122aabbdd","leds":{"count":1}}""";
            await StartAsync();
            var frame = FrameAsync([255, 0, 0], Desk, Other);
            Assert.Equal("192.168.1.2", Assert.Single(_sent).Target.Address.ToString());
            Assert.Equal(["unavailable", "accepted"], (await frame).Outcomes.Select(o => o.Outcome));
            var release = new DriverReleaseParameters { DeviceIds = [Other] };
            Assert.Equal("released", Assert.Single((await _driver.ReleaseDriverAsync(release, Token)).Outcomes).Outcome);
            Assert.Equal("nothing-to-release", Assert.Single((await _driver.ReleaseDriverAsync(release, Token)).Outcomes).Outcome);
            await _driver.ShutdownAsync(Token);
            Assert.Single(_sent);
        }

        private static Settings Load(string json)
        {
            var directory = Directory.CreateTempSubdirectory();
            try
            {
                File.WriteAllText(Path.Combine(directory.FullName, "settings.json"), json);
                return Settings.Load(directory.FullName);
            }
            finally
            {
                directory.Delete(true);
            }
        }

        private static Settings Configure(string sections, string key = Desk) =>
            Load($$$"""{"sections":{"{{{key}}}":{{{sections}}}}}""");

        private void SetCount(int count) =>
            _network.Info["192.168.1.1"] = $$$"""{"name":"Desk","mac":"001122aabbcc","leds":{"count":{{{count}}}}}""";

        private async Task<string[]> WriteAsync(params (string Id, string Rgb)[] sections)
        {
            var result = await _driver.WriteDriverFrameAsync(new DriverFrameParameters
            {
                Sequence = 1,
                Devices = sections.Select(s => new DriverFrameDevice
                {
                    DeviceId = Desk + ":" + s.Id,
                    Zones = [new DriverFrameZone { ZoneId = "main", Rgb = s.Rgb }]
                }).ToArray()
            }, Token);
            Assert.Equal(sections.Select(s => Desk + ":" + s.Id), result.Outcomes.Select(o => o.DeviceId));
            return result.Outcomes.Select(o => o.Outcome).ToArray();
        }

        private const string Split = """[{"id":"a","start":0,"count":1},{"id":"b","start":1,"count":2}]""";

        [Theory]
        [InlineData("MAC:001122AABBCC")]
        [InlineData("001122aabbcc")]
        [InlineData("00:11:22:AA:BB:CC")]
        [InlineData("00-11-22-aa-bb-cc")]
        public async Task Frame_UsesPhysicalOrder_WhenContiguousSectionsArriveReversed(string key)
        {
            SetCount(3);
            var devices = await StartAsync(Configure(Split, key));
            Assert.Equal([Desk + ":a", Desk + ":b"], devices.Select(d => d.DeviceId));
            Assert.Equal(["wled:001122aabbcc.a", "wled:001122aabbcc.b"], devices.Select(d => d.PhysicalId));
            Assert.Equal(["Desk - a", "Desk - b"], devices.Select(d => d.DisplayName));
            Assert.All(devices, d => Assert.Equal("main", Assert.Single(d.Zones).ZoneId));
            Assert.Equal([1, 2], devices.Select(d => d.Zones[0].LedCount));
            Assert.Equal(["accepted", "accepted"], await WriteAsync(("b", "BAUGBwgJ"), ("a", "AQID")));
            Assert.Equal<byte>([4, 2, 0, 0, 1, 2, 3, 4, 5, 6, 7, 8, 9], Assert.Single(_sent).Data);
        }

        [Fact]
        public async Task Frame_PreservesSiblingAndBlackGaps_WhenBatchesSpanPackets()
        {
            SetCount(491);
            await StartAsync(Configure("""[{"id":"first","start":0,"count":1},{"id":"edge","start":488,"count":2}]"""));
            Assert.Equal(["accepted"], await WriteAsync(("first", "AQID")));
            _sent.Clear();
            Assert.Equal(["accepted"], await WriteAsync(("edge", "AQIDBAUG")));
            Assert.Equal(2, _sent.Count);
            Assert.Equal<byte>([4, 2, 0, 0, 1, 2, 3, .. new byte[487 * 3], 1, 2, 3], _sent[0].Data);
            Assert.Equal<byte>([4, 2, 1, 233, 4, 5, 6, 0, 0, 0], _sent[1].Data);
        }

        [Fact]
        public async Task Discovery_RevalidatesOnlyReportedChanges_WhenStripShrinksAndGrows()
        {
            SetCount(3);
            await StartAsync(Configure(Split));
            await _driver.RefreshAsync(Token);
            Assert.Equal(0, _host.Changes);
            SetCount(2);
            await _driver.RefreshAsync(Token);
            await _driver.RefreshAsync(Token);
            var fallback = Assert.Single((await _driver.ListDriverDevicesAsync(Token)).Devices);
            Assert.Equal("main", Assert.Single(fallback.Zones).ZoneId);
            Assert.Equal(2, fallback.Zones[0].LedCount);
            SetCount(3);
            await _driver.RefreshAsync(Token);
            Assert.Equal(2, (await _driver.ListDriverDevicesAsync(Token)).Devices.Count);
            Assert.Equal(2, _host.Changes);
        }

        [Theory]
        [InlineData("null")]
        [InlineData("{}")]
        [InlineData("[]")]
        [InlineData("[null]")]
        [InlineData("""[{"id":"a","start":0,"start":1,"count":1}]""")]
        [InlineData("""[{"id":null,"start":0,"count":1}]""")]
        [InlineData("""[{"id":"a","count":1}]""")]
        [InlineData("""[{"id":"a","start":"0","count":1}]""")]
        [InlineData("""[{"id":"a","start":-1,"count":1}]""")]
        [InlineData("""[{"id":"a","start":0,"count":0}]""")]
        [InlineData("""[{"id":"a","start":2,"count":2}]""")]
        [InlineData("""[{"id":"a","start":2147483647,"count":1}]""")]
        [InlineData("""[{"id":"","start":0,"count":1}]""")]
        [InlineData("""[{"id":"bad id","start":0,"count":1}]""")]
        [InlineData("""[{"id":"a","start":0,"count":1},{"id":"a","start":1,"count":1}]""")]
        [InlineData("""[{"id":"a","start":1,"count":1},{"id":"b","start":0,"count":2}]""")]
        public void Settings_UsesMain_WhenSectionsInvalid(string sections)
        {
            Assert.Equal(new Section("main", 0, 3) { IsFallback = true }, Assert.Single(Configure(sections).SectionsFor(Desk, 3)));
        }

        [Fact]
        public void Settings_EnforcesProtocolLimits_WhenIdsOrArraysAreLong()
        {
            var entries = Enumerable.Range(0, 65).Select(i => new { id = i.ToString(), start = i, count = 1 });
            Assert.Equal(64, Configure(JsonSerializer.Serialize(entries.Take(64))).SectionsFor(Desk, 65).Length);
            Assert.Equal("main", Assert.Single(Configure(JsonSerializer.Serialize(entries)).SectionsFor(Desk, 65)).Id);
            var longId = new string('a', 65);
            Assert.Equal("main", Assert.Single(Configure($$"""[{"id":"{{longId}}","start":0,"count":1}]""").SectionsFor(Desk, 3)).Id);
        }

        [Theory]
        [InlineData("001122AABBCC")]
        [InlineData(Desk)]
        public void Settings_IsolatesFallback_WhenControllerKeysRepeat(string key)
        {
            var settings = Load($$$"""
                {"sections":{"{{{Desk}}}":{{{Split}}},"{{{key}}}":{{{Split}}},"{{{Other}}}":{{{Split}}}}}
                """);
            Assert.Equal("main", Assert.Single(settings.SectionsFor(Desk, 3)).Id);
            Assert.Equal(2, settings.SectionsFor(Other, 3).Length);
        }

        [Theory]
        [InlineData("{")]
        [InlineData("""{"sections":{},"sections":{"001122aabbcc":[{"id":"a","start":0,"count":1}]}}""")]
        [InlineData("""{"addresses":"192.168.1.1","sections":false}""")]
        [InlineData("""{"addresses":"192.168.1.1"}""")]
        public async Task Settings_IgnoresLegacyAddresses_WhenSettingsIncomplete(string json)
        {
            _network.Multicast = null;
            var settings = Load(json);
            Assert.True(Assert.Single(settings.SectionsFor(Desk, 3)).IsFallback);
            Assert.Empty(await StartAsync(settings));
            Assert.Empty(_network.Probes);
        }

        [Theory]
        [InlineData("unknown", "AQID")]
        [InlineData("b", "AQID")]
        [InlineData("b", "AQIDBAU=")]
        [InlineData("b", "AQID!!!!")]
        public async Task Frame_PreservesPreviousPixels_WhenSiblingInvalid(string id, string rgb)
        {
            SetCount(3);
            await StartAsync(Configure(Split));
            Assert.Equal(["accepted"], await WriteAsync(("b", "BAUGBwgJ")));
            _sent.Clear();
            Assert.Equal(["accepted", "rejected"], await WriteAsync(("a", "AQID"), (id, rgb)));
            Assert.Equal<byte>([4, 2, 0, 0, 1, 2, 3, 4, 5, 6, 7, 8, 9], Assert.Single(_sent).Data);
        }

        [Theory]
        [InlineData()]
        [InlineData("a")]
        [InlineData("main", "main")]
        public async Task Frame_RejectsDevice_WhenZoneListInvalid(params string[] ids)
        {
            SetCount(3);
            await StartAsync(Configure(Split));
            var result = await _driver.WriteDriverFrameAsync(new DriverFrameParameters
            {
                Sequence = 1,
                Devices = [new DriverFrameDevice
                {
                    DeviceId = Desk + ":a",
                    Zones = ids.Select(id => new DriverFrameZone { ZoneId = id, Rgb = "AQID" }).ToArray()
                }]
            }, Token);
            Assert.Equal("rejected", Assert.Single(result.Outcomes).Outcome);
            Assert.Empty(_sent);
        }

        [Fact]
        public async Task Discovery_PreservesDistinctIds_WhenSectionsMoveWithController()
        {
            string[] ids = ["main", "A", "a", "a:b", "a-b", "xxxxxxxxxxxxxxxxxxxxxxxxxxxxxx-23b3634e2751a892", new('x', 48), new('X', 64)];
            var name = new string('D', 130);
            _network.Info["192.168.1.1"] = $$$"""{"name":"{{{name}}}","mac":"001122aabbcc","leds":{"count":8}}""";
            var devices = await StartAsync(Configure(JsonSerializer.Serialize(ids.Select((id, start) => new { id, start, count = 1 }))));
            Assert.Equal(ids.Length, devices.Select(d => d.DeviceId).Distinct().Count());
            Assert.Equal(ids.Length, devices.Select(d => d.PhysicalId).Distinct().Count());
            Assert.All(devices, (d, i) =>
            {
                Assert.Matches(@"^mac:001122aabbcc:[A-Za-z0-9._:-]{1,47}$", d.DeviceId);
                Assert.Matches(@"^wled:001122aabbcc[.][a-z0-9._-]{1,110}$", d.PhysicalId);
                Assert.Equal(name[..(125 - ids[i].Length)] + " - " + ids[i], d.DisplayName);
                if (ids[i].Length <= 47)
                {
                    Assert.Equal(Desk + ":" + ids[i], d.DeviceId);
                }
            });
            await FrameAsync([4, 5, 6], devices[1].DeviceId);
            _sent.Clear();
            _network.Info["192.168.1.2"] = _network.Info["192.168.1.1"];
            _network.Info.Remove("192.168.1.1");
            await _driver.RefreshAsync(Token);
            var moved = (await _driver.ListDriverDevicesAsync(Token)).Devices;
            Assert.Equal(devices.Select(d => (d.DeviceId, d.PhysicalId)), moved.Select(d => (d.DeviceId, d.PhysicalId)));
            await FrameAsync([1, 2, 3], devices[0].DeviceId);
            Assert.Equal<byte>([1, 2, 3, 4, 5, 6], Assert.Single(_sent).Data[4..10]);
            Assert.Equal("192.168.1.2", Assert.Single(_sent).Target.Address.ToString());
        }

        [Fact]
        public async Task Discovery_SkipsWholeController_WhenOnlyOneSlotRemains()
        {
            SetCount(63);
            _network.Multicast = ["192.168.1.3", "192.168.1.2", "192.168.1.1"];
            _network.Info["192.168.1.2"] = """{"mac":"001122aabbdd","leds":{"count":3}}""";
            _network.Info["192.168.1.3"] = """{"mac":"001122aabbee","leds":{"count":1}}""";
            var many = JsonSerializer.Serialize(Enumerable.Range(0, 63).Select(start => new { id = $"s{start}", start, count = 1 }));
            var devices = await StartAsync(Load($$$"""{"sections":{"{{{Desk}}}":{{{many}}},"{{{Other}}}":{{{Split}}}}}"""));
            Assert.Equal(64, devices.Count);
            Assert.Equal("mac:001122aabbee", devices[^1].DeviceId);
            Assert.DoesNotContain(devices, d => d.DeviceId.StartsWith(Other, StringComparison.Ordinal));
            await _driver.RefreshAsync(Token);
            Assert.Equal(0, _host.Changes);
        }

        [Fact]
        public async Task Release_ClearsOnlyReleasedSlice_WhenSiblingContinues()
        {
            SetCount(3);
            await StartAsync(Configure("""[{"id":"a","start":0,"count":1},{"id":"b","start":1,"count":1},{"id":"c","start":2,"count":1}]"""));
            await WriteAsync(("a", "AQID"), ("b", "BAUG"));
            var release = new DriverReleaseParameters { DeviceIds = [Desk + ":a"] };
            Assert.Equal("released", Assert.Single((await _driver.ReleaseDriverAsync(release, Token)).Outcomes).Outcome);
            Assert.Single(_sent);
            await WriteAsync(("c", "BwgJ"));
            Assert.Equal<byte>([4, 2, 0, 0, 0, 0, 0, 4, 5, 6, 7, 8, 9], _sent.Last().Data);
        }

        [Fact]
        public async Task Frame_DropsCachedPixels_WhenStripGrows()
        {
            SetCount(3);
            await StartAsync(Configure(Split));
            await WriteAsync(("a", "AQID"));
            SetCount(4);
            await _driver.RefreshAsync(Token);
            await WriteAsync(("b", "BAUGBwgJ"));
            Assert.Equal<byte>([4, 2, 0, 0, 0, 0, 0, 4, 5, 6, 7, 8, 9, 0, 0, 0], _sent.Last().Data);
        }

        [Fact]
        public async Task Frame_DiscardsFailedUpdates_WhenControllerTimesOut()
        {
            SetCount(3);
            await StartAsync(Configure(Split));
            _network.Slow = "192.168.1.1";
            Assert.Equal(["unavailable", "unavailable"], await WriteAsync(("a", "AQID"), ("b", "BAUGBwgJ")));
            _network.Slow = null;
            await WriteAsync(("a", "AQID"));
            Assert.Equal<byte>([4, 2, 0, 0, 1, 2, 3, .. new byte[6]], Assert.Single(_sent).Data);
        }

        public void Dispose()
        {
            _driver?.Dispose();
            _http.Dispose();
        }

        private sealed class FakeHost : IPluginHost
        {
            public int Changes { get; private set; }

            public Task NotifyDriverStatusChangedAsync(CancellationToken cancellationToken)
            {
                Changes++;
                return Task.CompletedTask;
            }

            public Task NotifyStatusChangedAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
            public Task LogAsync(string message, CancellationToken cancellationToken) => throw new NotSupportedException();
        }

        private sealed class FakeHttp : HttpMessageHandler
        {
            public string? Service { get; private set; }
            public string? Slow { get; set; }
            public string[]? Multicast { get; set; } = ["192.168.1.1", "192.168.1.2"];
            public bool StallProbe { get; set; }
            public int ProbeDelay { get; set; }
            public string? SecondReply { get; set; }
            public bool ProbeCancelled { get; private set; }
            public List<Uri> Probes { get; } = [];
            public Dictionary<string, string> Info { get; } = new()
            {
                ["192.168.1.1"] = """{"name":"Desk","mac":"00:11:22:AA:BB:CC","leds":{"count":1}}"""
            };

            public Task<IEnumerable<string>> BrowseAsync(string service, CancellationToken token)
            {
                Service = service;
                return Task.FromResult<IEnumerable<string>>(Multicast ?? throw new IOException());
            }

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
            {
                Assert.Equal(HttpMethod.Get, request.Method);
                Assert.Equal("/json/info", request.RequestUri!.PathAndQuery);
                Probes.Add(request.RequestUri);
                if (!Info.TryGetValue(request.RequestUri.Host, out var json))
                {
                    if (StallProbe)
                    {
                        try
                        {
                            await Task.Delay(Timeout.Infinite, token);
                        }
                        finally
                        {
                            ProbeCancelled = token.IsCancellationRequested;
                        }
                    }
                    throw new HttpRequestException();
                }
                await Task.Delay(ProbeDelay, token);
                if (Probes.Count == 2 && SecondReply != null)
                {
                    json = SecondReply;
                }
                return new HttpResponseMessage { Content = new StringContent(json) };
            }
        }
    }
}
