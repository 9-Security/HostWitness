namespace WinDFIR.Core.Detection.Sigma;

/// <summary>One concrete event stream a rule applies to: channel(s), optional EventIDs, constraints and field renames.</summary>
internal sealed class SigmaLogSourceAlternative
{
    /// <summary>Null for a product-only rule, which applies to every channel.</summary>
    public IReadOnlySet<string>? Channels { get; init; }

    /// <summary>Null when the rule applies to every EventID of the channel (a <c>service</c> rule).</summary>
    public IReadOnlySet<int>? EventIds { get; init; }

    /// <summary>Extra field equality constraints (e.g. Sysmon EventType for registry_add).</summary>
    public IReadOnlyDictionary<string, string> Constraints { get; init; } = Empty;

    /// <summary>Rule field name → event field name (e.g. Image → NewProcessName for Security 4688).</summary>
    public IReadOnlyDictionary<string, string>? FieldMap { get; init; }

    private static readonly IReadOnlyDictionary<string, string> Empty = new Dictionary<string, string>();

    public bool Applies(SigmaEventView ev)
    {
        if (ev.Channel is null || (Channels is not null && !Channels.Contains(ev.Channel)))
            return false;
        if (EventIds is not null && (ev.EventId is null || !EventIds.Contains(ev.EventId.Value)))
            return false;
        foreach (var (field, value) in Constraints)
        {
            if (!string.Equals(ev.GetField(field), value, StringComparison.OrdinalIgnoreCase))
                return false;
        }
        return true;
    }
}

/// <summary>The resolved event streams for a rule's <c>logsource</c>.</summary>
internal sealed class SigmaLogSourceTarget
{
    public required IReadOnlyList<SigmaLogSourceAlternative> Alternatives { get; init; }
}

/// <summary>
/// Maps Sigma Windows <c>logsource</c> (category / service) onto event log channels and EventIDs.
/// Category→EventID mappings follow SigmaHQ's reference configuration (<c>tests/thor.yml</c>, release
/// r2026-07-01): Sysmon EventIDs per category, and Security 4688 with Image/ParentImage renamed for
/// process_creation. Categories with no event log source (e.g. file_access, file_rename from EDR
/// telemetry) are not mapped, and their rules are reported as unsupported rather than silently never matching.
/// </summary>
internal static class SigmaLogSource
{
    private const string Sysmon = "Microsoft-Windows-Sysmon/Operational";
    private const string SysmonLegacy = "Sysmon/Operational";
    private const string PowerShell = "Microsoft-Windows-PowerShell/Operational";
    private const string PowerShellCore = "PowerShellCore/Operational";
    private const string PowerShellClassic = "Windows PowerShell";

    private static readonly Dictionary<string, string[]> ServiceChannels = new(StringComparer.OrdinalIgnoreCase)
    {
        ["security"] = new[] { "Security" },
        ["system"] = new[] { "System" },
        ["application"] = new[] { "Application" },
        ["sysmon"] = new[] { Sysmon, SysmonLegacy },
        ["powershell"] = new[] { PowerShell, PowerShellCore },
        ["powershell-classic"] = new[] { PowerShellClassic },
        ["taskscheduler"] = new[] { "Microsoft-Windows-TaskScheduler/Operational" },
        ["wmi"] = new[] { "Microsoft-Windows-WMI-Activity/Operational" },
        ["windefend"] = new[] { "Microsoft-Windows-Windows Defender/Operational" },
        ["codeintegrity-operational"] = new[] { "Microsoft-Windows-CodeIntegrity/Operational" },
        ["firewall-as"] = new[] { "Microsoft-Windows-Windows Firewall With Advanced Security/Firewall" },
        ["bits-client"] = new[] { "Microsoft-Windows-Bits-Client/Operational" },
        ["dns-client"] = new[] { "Microsoft-Windows-DNS Client Events/Operational" },
        ["ntlm"] = new[] { "Microsoft-Windows-NTLM/Operational" },
        ["applocker"] = new[]
        {
            "Microsoft-Windows-AppLocker/MSI and Script", "Microsoft-Windows-AppLocker/EXE and DLL",
            "Microsoft-Windows-AppLocker/Packaged app-Deployment", "Microsoft-Windows-AppLocker/Packaged app-Execution"
        },
        ["appxdeployment-server"] = new[] { "Microsoft-Windows-AppXDeploymentServer/Operational" },
        ["appxpackaging-om"] = new[] { "Microsoft-Windows-AppxPackaging/Operational" },
        ["appmodel-runtime"] = new[] { "Microsoft-Windows-AppModel-Runtime/Admin" },
        ["terminalservices-localsessionmanager"] = new[] { "Microsoft-Windows-TerminalServices-LocalSessionManager/Operational" },
        ["smbclient-security"] = new[] { "Microsoft-Windows-SmbClient/Security" },
        ["smbserver-connectivity"] = new[] { "Microsoft-Windows-SMBServer/Connectivity" },
        ["security-mitigations"] = new[] { "Microsoft-Windows-Security-Mitigations/Kernel Mode", "Microsoft-Windows-Security-Mitigations/User Mode" },
        ["shell-core"] = new[] { "Microsoft-Windows-Shell-Core/Operational" },
        ["openssh"] = new[] { "OpenSSH/Operational" },
        ["lsa-server"] = new[] { "Microsoft-Windows-LSA/Operational" },
        ["capi2"] = new[] { "Microsoft-Windows-CAPI2/Operational" },
        ["diagnosis-scripted"] = new[] { "Microsoft-Windows-Diagnosis-Scripted/Operational" },
        ["certificateservicesclient-lifecycle-system"] = new[] { "Microsoft-Windows-CertificateServicesClient-Lifecycle-System/Operational" },
        ["msexchange-management"] = new[] { "MSExchange Management" },
        ["printservice-admin"] = new[] { "Microsoft-Windows-PrintService/Admin" },
        ["printservice-operational"] = new[] { "Microsoft-Windows-PrintService/Operational" },
        ["dhcp"] = new[] { "Microsoft-Windows-DHCP-Server/Operational" },
        ["smbclient-connectivity"] = new[] { "Microsoft-Windows-SmbClient/Connectivity" },
        ["ldap"] = new[] { "Microsoft-Windows-LDAP-Client/Debug" },
        ["bitlocker"] = new[] { "Microsoft-Windows-BitLocker/BitLocker Management" },
        ["vhdmp"] = new[] { "Microsoft-Windows-VHDMP/Operational" },
        ["kernel-shimengine"] = new[] { "Microsoft-Windows-Kernel-ShimEngine/Operational", "Microsoft-Windows-Kernel-ShimEngine/Diagnostic" },
        ["application-experience"] = new[]
        {
            "Microsoft-Windows-Application-Experience/Program-Telemetry",
            "Microsoft-Windows-Application-Experience/Program-Compatibility-Assistant"
        },
        ["ntfs"] = new[] { "Microsoft-Windows-Ntfs/Operational" },
        ["hyper-v-worker"] = new[] { "Microsoft-Windows-Hyper-V-Worker" },
        ["kernel-event-tracing"] = new[] { "Microsoft-Windows-Kernel-EventTracing" },
        ["sense"] = new[] { "Microsoft-Windows-SENSE/Operational" },
        ["servicebus-client"] = new[] { "Microsoft-ServiceBus-Client/Admin", "Microsoft-ServiceBus-Client/Operational" },
        ["microsoft-servicebus-client"] = new[] { "Microsoft-ServiceBus-Client/Admin", "Microsoft-ServiceBus-Client/Operational" },
        ["iis-configuration"] = new[] { "Microsoft-IIS-Configuration/Operational" },
        // Not in thor.yml: channel names from the rules' own logsource definitions.
        ["dns-server"] = new[] { "DNS Server" },
        ["driver-framework"] = new[] { "Microsoft-Windows-DriverFrameworks-UserMode/Operational" }
    };

    /// <summary>Category → (service, EventIDs, constraints, field map) alternatives.</summary>
    private static readonly Dictionary<string, (string Service, int[] EventIds, Dictionary<string, string>? Constraints, Dictionary<string, string>? FieldMap)[]> Categories =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["process_creation"] = new[]
            {
                ("sysmon", new[] { 1 }, (Dictionary<string, string>?)null, (Dictionary<string, string>?)null),
                ("security", new[] { 4688 }, null, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["Image"] = "NewProcessName",
                    ["ParentImage"] = "ParentProcessName"
                })
            },
            ["file_change"] = SysmonIds(2),
            ["network_connection"] = SysmonIds(3),
            ["sysmon_status"] = SysmonIds(4, 16),
            ["process_termination"] = SysmonIds(5),
            ["driver_load"] = SysmonIds(6),
            ["image_load"] = SysmonIds(7),
            ["create_remote_thread"] = SysmonIds(8),
            ["raw_access_thread"] = SysmonIds(9),
            ["process_access"] = SysmonIds(10),
            ["file_event"] = SysmonIds(11),
            ["registry_event"] = SysmonIds(12, 13, 14),
            ["registry_add"] = SysmonWhere(12, "EventType", "CreateKey"),
            ["registry_delete"] = new[]
            {
                ("sysmon", new[] { 12 }, (Dictionary<string, string>?)new Dictionary<string, string> { ["EventType"] = "DeleteKey" }, (Dictionary<string, string>?)null),
                ("sysmon", new[] { 12 }, new Dictionary<string, string> { ["EventType"] = "DeleteValue" }, null)
            },
            ["registry_set"] = SysmonIds(13),
            ["registry_rename"] = SysmonIds(14),
            ["create_stream_hash"] = SysmonIds(15),
            ["pipe_created"] = SysmonIds(17, 18),
            ["wmi_event"] = SysmonIds(19, 20, 21),
            ["dns_query"] = SysmonIds(22),
            ["file_delete"] = SysmonIds(23),
            ["clipboard_change"] = SysmonIds(24),
            ["process_tampering"] = SysmonIds(25),
            ["file_delete_detected"] = SysmonIds(26),
            ["file_block_executable"] = SysmonIds(27),
            ["file_block_shredding"] = SysmonIds(28),
            ["file_executable_detected"] = SysmonIds(29),
            ["sysmon_error"] = SysmonIds(255),
            ["ps_module"] = new[] { ("powershell", new[] { 4103 }, (Dictionary<string, string>?)null, (Dictionary<string, string>?)null) },
            ["ps_script"] = new[] { ("powershell", new[] { 4104 }, (Dictionary<string, string>?)null, (Dictionary<string, string>?)null) },
            ["ps_classic_start"] = new[] { ("powershell-classic", new[] { 400 }, (Dictionary<string, string>?)null, (Dictionary<string, string>?)null) },
            ["ps_classic_provider_start"] = new[] { ("powershell-classic", new[] { 600 }, (Dictionary<string, string>?)null, (Dictionary<string, string>?)null) },
            ["ps_classic_script"] = new[] { ("powershell-classic", new[] { 800 }, (Dictionary<string, string>?)null, (Dictionary<string, string>?)null) }
        };

    /// <summary>Resolves a rule's logsource; throws <see cref="SigmaRuleException"/> when it is not supported.</summary>
    public static SigmaLogSourceTarget Resolve(string? product, string? category, string? service)
    {
        if (!string.Equals(product, "windows", StringComparison.OrdinalIgnoreCase))
            throw new SigmaRuleException($"Log source product '{product ?? "(none)"}' is not supported (only windows).");

        if (!string.IsNullOrWhiteSpace(category))
        {
            if (!Categories.TryGetValue(category, out var entries))
                throw new SigmaRuleException($"Log source category '{category}' has no event log mapping.");

            var alternatives = entries
                .Where(e => string.IsNullOrWhiteSpace(service) || string.Equals(service, e.Service, StringComparison.OrdinalIgnoreCase))
                .Select(e => new SigmaLogSourceAlternative
                {
                    Channels = ChannelSet(e.Service),
                    EventIds = new HashSet<int>(e.EventIds),
                    Constraints = e.Constraints ?? new Dictionary<string, string>(),
                    FieldMap = e.FieldMap
                })
                .ToList();
            if (alternatives.Count == 0)
                throw new SigmaRuleException($"Log source category '{category}' with service '{service}' has no event log mapping.");
            return new SigmaLogSourceTarget { Alternatives = alternatives };
        }

        if (!string.IsNullOrWhiteSpace(service))
        {
            if (!ServiceChannels.ContainsKey(service))
                throw new SigmaRuleException($"Log source service '{service}' has no event log mapping.");
            return new SigmaLogSourceTarget
            {
                Alternatives = new[] { new SigmaLogSourceAlternative { Channels = ChannelSet(service) } }
            };
        }

        // Product-only rule (e.g. keyword hunts across all Windows logs): applies to every channel.
        return new SigmaLogSourceTarget { Alternatives = new[] { new SigmaLogSourceAlternative { Channels = null } } };
    }

    private static HashSet<string> ChannelSet(string service) =>
        new(ServiceChannels[service], StringComparer.OrdinalIgnoreCase);

    private static (string, int[], Dictionary<string, string>?, Dictionary<string, string>?)[] SysmonIds(params int[] ids) =>
        new[] { ("sysmon", ids, (Dictionary<string, string>?)null, (Dictionary<string, string>?)null) };

    private static (string, int[], Dictionary<string, string>?, Dictionary<string, string>?)[] SysmonWhere(int id, string field, string value) =>
        new[] { ("sysmon", new[] { id }, (Dictionary<string, string>?)new Dictionary<string, string> { [field] = value }, (Dictionary<string, string>?)null) };
}
