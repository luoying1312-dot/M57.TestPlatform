using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using M57.Core.Comm.Can;
using M57.Core.Comm.Fengke;
using M57.Core.Engine;

namespace M57.Core.Scripts;

internal sealed record FigKeyResource(string Id, string Type, JsonObject Connection, bool Simulated)
{
    public string Protocol => Connection.GetString("protocol").ToUpperInvariant();

    public CanBusConfig CanConfig()
    {
        if (Connection.GetBool("listenOnly", false))
            throw new TestSetupException($"CAN resource {Id} requires listen-only mode, which the current driver cannot guarantee.");
        var address = Protocol switch
        {
            "FKVCI" => FkVciChannel(),
            "PCAN" => FigKeyValues.Required(Connection, "address"),
            _ => throw new TestSetupException($"CAN resource {Id} protocol {Protocol} supports FKVCI or PCAN.")
        };
        return new CanBusConfig
        {
            Channel = address,
            Bitrate = FigKeyValues.Integer(Connection, "bitrate", 500_000, 1),
            DataBitrate = FigKeyValues.Integer(Connection, "dataBitrate", 2_000_000, 1),
            Fd = Connection.GetBool("canFd", true)
        };
    }

    public string FkVciChannel()
    {
        if (Protocol != "FKVCI") throw new TestSetupException($"Resource {Id} requires an FKVCI connection.");
        var position = FigKeyValues.Integer(Connection, "position", FigKeyValues.Integer(Connection, "deviceIndex", 1, 0, 15), 0, 15);
        if (Connection["deviceIndex"] is not null && position != FigKeyValues.Integer(Connection, "deviceIndex", min: 0, max: 15))
            throw new TestSetupException($"Resource {Id} position does not match deviceIndex.");
        var channel = FigKeyValues.Integer(Connection, "channel", 0, 0, 7);
        var local = Ipv4(Connection.GetString("localIp", "0.0.0.0"), "localIp").GetAddressBytes();
        if (local.Any(x => x != 0) && (local[0] != 192 || local[1] != 168 || local[2] != 201 || local[3] is 0 or 255))
            throw new TestSetupException("FKVCI localIp must be 192.168.201.1 to 192.168.201.254, or 0.0.0.0.");
        return FkVciCanAdapter.FormatChannel(position, channel, local[3]);
    }

    public string SwitchAddress()
    {
        var parts = FigKeyValues.Required(Connection, "address").Split('/');
        if (parts.Length != 2 || !int.TryParse(parts[1], out var port) || port < 1)
            throw new TestSetupException($"Switch resource {Id} address must be IP/DUT_Index.");
        return $"{Ipv4(parts[0], "Switch IP")}/{port}";
    }

    public string ScpiAddress()
    {
        var address = Connection.GetString("visaResourceName").Trim();
        if (address.Length > 0) return $"VISA:{address}";
        var alias = Connection.GetString("niMaxAlias").Trim();
        if (alias.Length > 0) return $"VISA:{alias}";
        address = FigKeyValues.Required(Connection, "address");
        return Protocol == "VISA" && !address.StartsWith("VISA:", StringComparison.OrdinalIgnoreCase) ? $"VISA:{address}" : address;
    }

    public static IPAddress Ipv4(string text, string field) =>
        IPAddress.TryParse(text, out var address) && address.AddressFamily == AddressFamily.InterNetwork &&
        text.Split('.').Length == 4
            ? address : throw new TestSetupException($"{field} requires an IPv4 address, got '{text}'.");
}

internal sealed class FigKeyResources
{
    private readonly bool _simulation;
    private readonly Dictionary<string, JsonObject> _definitions = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<JsonObject>> _aliases = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _bindings = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, FigKeyResource> _switchPorts = new(StringComparer.OrdinalIgnoreCase);
    private readonly string _stationId;

    public FigKeyResources(FigKeySequence sequence, TestContext ctx)
    {
        _simulation = ctx.Simulated;
        _stationId = $"ST{ctx.StationIndex + 1:D2}";
        var bench = ctx.Hub.Bench;
        var station = bench?.Station(ctx.StationIndex);
        var stationBindings = new Dictionary<string, string>(station?.FigKeyResourceBindings ?? [], StringComparer.OrdinalIgnoreCase);
        foreach (var node in sequence.Bindings)
        {
            var binding = node as JsonObject ?? throw new TestSetupException("FigKey resource declaration must be a JSON object.");
            var role = FigKeyValues.Required(binding, "role");
            var configured = binding.GetString("binding").Trim();
            var effective = configured.Length == 0 ? stationBindings.GetValueOrDefault(role, "")
                : ResolveBindingExpression(configured, stationBindings);
            if (effective.Length == 0 && _simulation) effective = role;
            if (!_bindings.TryAdd(role, effective))
                throw new TestSetupException($"Duplicate FigKey resource role {role} in sequence.");
        }
        var resourceFile = ResolveFile(sequence, bench?.FilePath,
            station?.FigKeyResourcesPath is { Length: > 0 } stationPath ? stationPath : bench?.FigKeyResourcesPath, "instruments.json");
        if (resourceFile is not null)
        {
            var root = ReadFile(resourceFile);
            if (root["resources"] is not JsonArray definitions)
                throw new TestSetupException($"Instrument config {resourceFile} is missing resources array.");
            foreach (var node in definitions)
            {
                var definition = node as JsonObject ?? throw new TestSetupException("FigKey instruments.json resources entries must be objects.");
                var id = FigKeyValues.Required(definition, "resourceId");
                if (!_definitions.TryAdd(id, definition))
                    throw new TestSetupException($"Duplicate FigKey resource {id} in instrument config.");
                if (definition["aliases"] is JsonArray aliases)
                    foreach (var alias in aliases)
                    {
                        if (alias?.ToString().Trim() is not { Length: > 0 } name) continue;
                        if (!_aliases.TryGetValue(name, out var values)) _aliases[name] = values = [];
                        if (!values.Contains(definition)) values.Add(definition);
                    }
            }
        }

        var topologyFile = ResolveFile(sequence, bench?.FilePath, bench?.FigKeySwitchTopologyPath, "FigKey.Plugin.NetworkSwitch.json");
        if (topologyFile is not null) LoadSwitchTopology(ReadFile(topologyFile), _stationId);
    }

    public IEnumerable<KeyValuePair<string, string>> RoleBindings => _bindings;

    public FigKeyResource Get(string id, string expectedType)
    {
        id = Bound(id);
        if (FindDefinition(id) is { } definition)
        {
            if (!definition.GetBool("enabled", true)) throw new TestSetupException($"FigKey resource {id} is disabled.");
            var type = definition.GetString("type");
            if (!MatchesType(expectedType, type)) throw new TestSetupException($"FigKey resource {id} has type {type}, expected {expectedType}.");
            ValidateMode(id, definition.GetBool("simulated", false));
            var policy = definition.GetString("deviceIdentityPolicy", "Disabled");
            if (!_simulation && !policy.Equals("Disabled", StringComparison.OrdinalIgnoreCase))
                throw new TestSetupException($"FigKey resource {id} has device identity check {policy} enabled, requiring an applicable identity verification driver.");
            return new FigKeyResource(definition.GetString("resourceId"), type, FigKeySequenceLoader.Object(definition, "connection"), _simulation);
        }
        if (_simulation) return new FigKeyResource(id, expectedType, new JsonObject(), true);
        throw new TestSetupException($"FigKey resource {id} not found; please configure a {expectedType} resource in instruments.json.");
    }

    public FigKeyResource GetAny(string id)
    {
        var bound = Bound(id);
        if (FindDefinition(bound) is not { } definition)
            throw new TestSetupException($"Cannot find sequence-declared FigKey resource {bound}.");
        return Get(id, definition.GetString("type"));
    }

    private string Bound(string id)
    {
        var value = _bindings.GetValueOrDefault(id, id);
        return value.Length > 0 ? value : throw new TestSetupException($"Station {_stationId} has no FigKey resource role {id} bound.");
    }

    private JsonObject? FindDefinition(string id)
    {
        if (_definitions.TryGetValue(id, out var exact)) return exact;
        if (!_aliases.TryGetValue(id, out var aliases)) return null;
        var enabled = aliases.Where(entry => entry.GetBool("enabled", true)).ToArray();
        if (enabled.Length == 1) return enabled[0];
        if (enabled.Length == 0 && aliases.Count == 1) return aliases[0];
        throw new TestSetupException($"FigKey alias {id} maps to multiple devices; specify a resource ID in {_stationId} FigKeyResourceBindings or sequence resource declaration.");
    }

    private static string ResolveBindingExpression(string binding, Dictionary<string, string> stationBindings)
    {
        foreach (var scope in new[] { "Resource.", "Station." })
        {
            var start = "$" + "{" + scope;
            if (binding.StartsWith(start, StringComparison.OrdinalIgnoreCase) && binding.EndsWith('}'))
                return stationBindings.GetValueOrDefault(binding[start.Length..^1], "");
        }
        return binding;
    }

    public FigKeyResource Switch(JsonObject p)
    {
        var ethernet = p.GetString("ethernet").Trim();
        if (ethernet.Length == 0) return Get(FigKeyValues.Required(p, "resourceId"), "NetworkSwitch");
        if (_switchPorts.TryGetValue(ethernet, out var port))
        {
            ValidateMode(ethernet, port.Simulated);
            return port;
        }
        if (_simulation) return new FigKeyResource(ethernet, "NetworkSwitch", new JsonObject(), true);
        throw new TestSetupException($"Station {ethernet} has no FigKey switch port mapping.");
    }

    private static bool MatchesType(string expected, string actual) =>
        expected == "Visa" ? actual is "Dmm" or "PowerSupply" or "Instrument" or "VisaInstrument" or "Oscilloscope" or "ElectronicLoad" or "SignalGenerator"
        : expected == "PowerSupply" && actual == "ElectronicLoad" ? true
        : expected.Equals(actual, StringComparison.OrdinalIgnoreCase);

    private void ValidateMode(string id, bool simulated)
    {
        if (!_simulation && simulated)
            throw new TestSetupException($"FigKey resource {id} is configured for simulation; select engineering simulation mode or configure a real hardware connection.");
    }

    private void LoadSwitchTopology(JsonObject root, string stationId)
    {
        var switches = FigKeySequenceLoader.Array(root, "switches").OfType<JsonObject>()
            .ToDictionary(s => FigKeyValues.Required(s, "name"), StringComparer.OrdinalIgnoreCase);
        foreach (var node in FigKeySequenceLoader.Array(root, "ports").OfType<JsonObject>())
        {
            if (!node.GetString("station").Equals(stationId, StringComparison.OrdinalIgnoreCase)) continue;
            var ethernet = FigKeyValues.Required(node, "ethernet");
            var name = FigKeyValues.Required(node, "switch");
            if (!switches.TryGetValue(name, out var device))
                throw new TestSetupException($"Station {stationId} {ethernet} references unconfigured switch {name}.");
            var address = $"{FigKeyValues.Required(device, "ip")}/{FigKeyValues.Integer(node, "port", min: 1)}";
            if (!_switchPorts.TryAdd(ethernet, new FigKeyResource(ethernet, "NetworkSwitch",
                new JsonObject { ["address"] = address, ["switchName"] = name, ["ethernet"] = ethernet },
                _simulation || device.GetBool("simulated", false))))
                throw new TestSetupException($"Station {stationId} has duplicate switch port configuration for {ethernet}.");
        }
    }

    private static string? ResolveFile(FigKeySequence sequence, string? benchPath, string? configured, string localName)
    {
        var sequenceDir = Path.GetDirectoryName(sequence.Path)!;
        if (string.IsNullOrWhiteSpace(configured))
        {
            var nearby = Path.Combine(sequenceDir, localName);
            return File.Exists(nearby) ? nearby : null;
        }
        var baseDir = string.IsNullOrEmpty(benchPath) ? sequenceDir : Path.GetDirectoryName(Path.GetFullPath(benchPath))!;
        var path = Path.GetFullPath(configured, baseDir);
        if (!File.Exists(path)) throw new TestSetupException($"Configured FigKey file not found: {path}.");
        return path;
    }

    private static JsonObject ReadFile(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        return JsonNode.Parse(stream, documentOptions: new JsonDocumentOptions
        {
            CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true
        }) as JsonObject ?? throw new TestSetupException($"FigKey config {path} must be a JSON object.");
    }

    public static string ResourceKey(FigKeyResource item) => item.Type switch
    {
        "CanAdapter" => CanKey(item),
        "LinAdapter" => FkKey("LIN", item.FkVciChannel()),
        "Rsu" => $"RSU:{item.Connection.GetString("subnetPrefix", "192.168.201")}:{FigKeyValues.Integer(item.Connection, "port", 8080, 1, 65535)}",
        "NetworkSwitch" => "SWITCH:" + item.SwitchAddress(),
        _ => "SCPI:" + item.ScpiAddress()
    };

    private static string CanKey(FigKeyResource item)
    {
        var config = item.CanConfig();
        if (item.Protocol != "FKVCI") return $"CAN:{config.Channel}";
        return FkKey("CAN", config.Channel);
    }

    private static string FkKey(string kind, string address)
    {
        var (device, channel, _) = FkVciCanAdapter.ParseChannel(address);
        return $"{kind}:FKVCI:{device}:{channel}";
    }
}
