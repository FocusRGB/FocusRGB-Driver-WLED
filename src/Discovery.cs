using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Zeroconf;

namespace FocusRgb.Driver.Wled
{
    internal sealed record Section(string Id, int Start, int Count);

    internal sealed record Strip(string Id, string Name, int Count, IPEndPoint? Endpoint, Section[] Sections)
    {
        public IReadOnlyDictionary<string, Section> ById { get; } = Sections.ToDictionary(s => s.Id);

        public bool Equals(Strip? other) => other != null && Id == other.Id && Name == other.Name
            && Count == other.Count && Equals(Endpoint, other.Endpoint) && Sections.SequenceEqual(other.Sections);

        public override int GetHashCode() => HashCode.Combine(Id, Name, Count, Endpoint);
    }

    internal sealed class Settings(string addresses = "")
    {
        private static readonly JsonSerializerOptions SectionOptions = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            RespectRequiredConstructorParameters = true,
            AllowDuplicateProperties = false
        };

        public string Addresses { get; } = addresses;
        private readonly Dictionary<string, Section[]?> _sections = [];

        public static Settings Load(string? directory)
        {
            if (string.IsNullOrWhiteSpace(directory))
            {
                return new();
            }

            try
            {
                var file = new FileInfo(Path.Combine(directory, "settings.json"));
                if (!file.Exists)
                {
                    return new();
                }
                if (file.Length > 1024 * 1024)
                {
                    throw new JsonException();
                }
                using var json = JsonDocument.Parse(File.ReadAllText(file.FullName));
                var root = json.RootElement;
                var addresses = "";
                if (root.TryGetProperty("addresses", out var manual))
                {
                    if (manual.ValueKind == JsonValueKind.String)
                    {
                        addresses = manual.GetString()!;
                    }
                    else
                    {
                        Console.Error.WriteLine("Cannot read manual addresses. Check WLED settings.");
                    }
                }
                var settings = new Settings(addresses);
                if (root.EnumerateObject().Count(p => p.NameEquals("sections")) > 1)
                {
                    Console.Error.WriteLine("Duplicate WLED sections settings. Using main zones.");
                }
                else if (root.TryGetProperty("sections", out var sections))
                {
                    settings.ReadSections(sections);
                }
                return settings;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException
                or InvalidOperationException)
            {
                Console.Error.WriteLine("Cannot read WLED settings. Using automatic discovery and main zones.");
                return new();
            }
        }

        public static string? NormalizeMac(string? raw)
        {
            if (raw is not { Length: 12 or 17 } ||
                !Regex.IsMatch(raw, @"\A(?:[0-9a-fA-F]{12}|(?:[0-9a-fA-F]{2}[:-]){5}[0-9a-fA-F]{2})\z"))
            {
                return null;
            }
            var mac = raw.Replace(":", "").Replace("-", "").ToLowerInvariant();
            return mac is "000000000000" or "ffffffffffff" ? null : mac;
        }

        private void ReadSections(JsonElement sections)
        {
            if (sections.ValueKind != JsonValueKind.Object)
            {
                Console.Error.WriteLine("WLED sections must be an object. Using main zones.");
                return;
            }
            foreach (var entry in sections.EnumerateObject())
            {
                var key = entry.Name;
                var mac = NormalizeMac(key.StartsWith("mac:", StringComparison.OrdinalIgnoreCase) ? key[4..] : key);
                if (mac == null)
                {
                    Console.Error.WriteLine("Ignoring WLED sections with an invalid MAC key.");
                    continue;
                }
                var id = "mac:" + mac;
                if (!_sections.TryAdd(id, null))
                {
                    _sections[id] = null;
                    Console.Error.WriteLine($"Duplicate WLED sections key for {id}. Using main.");
                    continue;
                }
                try
                {
                    _sections[id] = ParseSections(entry.Value);
                }
                catch (JsonException)
                {
                    Console.Error.WriteLine($"Invalid WLED sections for {id}. Check IDs and ranges. Using main.");
                }
            }
        }

        private static Section[] ParseSections(JsonElement value)
        {
            if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() is < 1 or > 64)
            {
                throw new JsonException();
            }
            var sections = value.Deserialize<Section[]>(SectionOptions)!;
            var ids = new HashSet<string>();
            long end = 0;
            if (sections.Contains(null))
            {
                throw new JsonException();
            }
            foreach (var section in sections.OrderBy(s => s.Start))
            {
                if (section.Id is not { Length: >= 1 and <= 64 } || !Regex.IsMatch(section.Id, @"\A[A-Za-z0-9._:-]+\z")
                    || !ids.Add(section.Id) || section.Start < end || section.Count < 1)
                {
                    throw new JsonException();
                }
                end = (long)section.Start + section.Count;
            }
            return sections;
        }

        public Section[] SectionsFor(string id, int count)
        {
            if (_sections.GetValueOrDefault(id) is { } sections)
            {
                if (sections.All(s => (long)s.Start + s.Count <= count))
                {
                    return sections;
                }
                Console.Error.WriteLine($"WLED sections for {id} exceed {count} LEDs. Using main.");
            }
            return [new("main", 0, count)];
        }
    }

    internal sealed class Discovery(HttpClient http, Settings settings,
        Func<string, CancellationToken, Task<IEnumerable<string>>> browse)
    {
        public static async Task<IEnumerable<string>> BrowseAsync(string service, CancellationToken token)
        {
            var results = await ZeroconfResolver.ResolveAsync(service, TimeSpan.FromSeconds(1),
                retries: 1, cancellationToken: token);
            return results.SelectMany(host => host.IPAddresses).ToArray();
        }

        public async Task<(Dictionary<string, Strip> Devices, ILookup<IPAddress, string> Claims)> ScanAsync(
            IEnumerable<string> known, CancellationToken token)
        {
            IEnumerable<string> discovered = [];
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(1500);
            try
            {
                discovered = await browse("_wled._tcp.local.", timeout.Token).WaitAsync(timeout.Token);
            }
            catch (Exception) when (!token.IsCancellationRequested)
            {
                // A failed multicast scan must leave manual discovery available.
                Console.Error.WriteLine("WLED multicast discovery failed.");
            }

            var hosts = settings.Addresses.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Concat(known).Concat(discovered).Distinct(StringComparer.OrdinalIgnoreCase).Take(64);
            var results = await Task.WhenAll(hosts.Select(host => ProbeAsync(host, token)));
            var devices = new Dictionary<string, Strip>();
            // Keep MAC claims even when a controller has invalid settings or a duplicate MAC.
            var claims = results.OfType<Probe>().ToLookup(p => p.Address, p => p.Id);
            foreach (var result in results.OfType<Probe>())
            {
                if (result.Device is not { } strip)
                {
                    continue;
                }
                if (devices.TryGetValue(strip.Id, out var previous) && !Equals(previous.Endpoint, strip.Endpoint))
                {
                    // Different endpoints claiming one MAC cannot safely receive output.
                    devices[strip.Id] = previous with { Endpoint = null };
                    continue;
                }
                devices[strip.Id] = claims[result.Address].Any(id => id != strip.Id)
                    ? strip with { Endpoint = null } : strip;
            }
            return (devices, claims);
        }

        private sealed record Info(string? Name, string? Mac, LedInfo? Leds, [property: JsonPropertyName("udpport")] int? Port);
        private sealed record LedInfo(int Count);

        private sealed record Probe(IPAddress Address, string Id, Strip? Device);

        private async Task<Probe?> ProbeAsync(string host, CancellationToken token)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(2500);
            try
            {
                if (!IPAddress.TryParse(host, out var address))
                {
                    if (Uri.CheckHostName(host) != UriHostNameType.Dns)
                    {
                        return null;
                    }
                    address = (await Dns.GetHostAddressesAsync(host, AddressFamily.InterNetwork, deadline.Token))
                        .FirstOrDefault(IsLan);
                }
                if (address is null || !IsLan(address))
                {
                    return null;
                }

                using var response = await http.GetAsync($"http://{address}/json/info", deadline.Token);
                response.EnsureSuccessStatusCode();
                var info = JsonSerializer.Deserialize<Info>(await response.Content.ReadAsByteArrayAsync(deadline.Token),
                    JsonSerializerOptions.Web);
                if (info == null || Settings.NormalizeMac(info.Mac) is not { } mac)
                {
                    return null;
                }
                var id = "mac:" + mac;
                if (info.Leds?.Count is not (>= 1 and <= 65536) || info.Port is < 1 or > 65535)
                {
                    return new Probe(address, id, null);
                }
                var name = info.Name?.Trim();
                return new Probe(address, id, new Strip(id, name is { Length: > 0 and <= 128 } ? name : "WLED " + mac,
                    info.Leds.Count, new IPEndPoint(address, info.Port ?? 21324), settings.SectionsFor(id, info.Leds.Count)));
            }
            catch (Exception ex) when (ex is HttpRequestException or SocketException or JsonException
                or OperationCanceledException or ArgumentException or IOException)
            {
                token.ThrowIfCancellationRequested();
                return null;
            }
        }

        private static bool IsLan(IPAddress address) => address.GetAddressBytes() is
            [10, _, _, _] or [172, >= 16 and <= 31, _, _] or [192, 168, _, _] or [169, 254, _, _];
    }
}
