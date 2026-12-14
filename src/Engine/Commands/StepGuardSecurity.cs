using System.Text.RegularExpressions;

namespace OptimizationTool.Engine.Commands;

/// <summary>
/// The red <see cref="StepTags.Security"/> tag (coordinator, phase 2 part G): plain forms that switch a protection off.
/// Allowed, never blocked; the tag comes on top of the step's other tags.
/// <list type="bullet">
/// <item>Antivirus and firewall services stopped, paused, deleted or disabled (<see cref="SecurityServices"/>): Stop-Service,
/// Suspend-Service, Set-Service -StartupType Disabled or -Status Stopped/Paused, sc.exe stop/pause/delete/config start=
/// disabled, net stop/pause, and the service's Start value set to 4 in the registry.</item>
/// <item>Defender protections off: Set-MpPreference with a <see cref="MpDisable"/> parameter true; the Defender policy values
/// (DisableAntiSpyware, DisableAntiVirus, Real-Time Protection's Disable… values) set to 1.</item>
/// <item>A firewall profile off: Set-NetFirewallProfile -Enabled False; netsh advfirewall set … state off; netsh firewall
/// set opmode disable; EnableFirewall = 0 under the firewall policy or the service's profile keys.</item>
/// <item>UAC off: EnableLUA = 0, or ConsentPromptBehaviorAdmin = 0, under …\CurrentVersion\Policies\System.</item>
/// <item>SmartScreen off: EnableSmartScreen = 0 (Windows policy), SmartScreenEnabled = Off (Explorer), SmartScreenEnabled = 0
/// (Edge policy), EnableWebContentEvaluation = 0 (AppHost).</item>
/// </list>
/// A name or value that is not a constant gets the tag when the rest of the form matches (it may switch the protection off).
/// </summary>
internal sealed partial class StepGuardWalk
{
    /// <summary>Defender, Defender for Endpoint, Defender network inspection, the firewall, its filtering engine, Security Center, and their drivers.</summary>
    private static readonly string[] SecurityServices = ["windefend", "sense", "wdnissvc", "mpssvc", "bfe", "wscsvc", "wdfilter", "wdboot", "mpsdrv"];

    /// <summary>Words of those services' display names ("Microsoft Defender Antivirus Service", "Windows Defender Firewall", …).</summary>
    private static readonly string[] SecurityDisplayWords = ["defender", "firewall", "base filtering engine", "security center"];

    private static bool SecurityService(string name)
    {
        var n = name.Trim().ToLowerInvariant();
        if (n.Length == 0) return false;
        if (StepGuardPaths.HasWildcard(n))
        {
            var pattern = "^" + Regex.Escape(n).Replace(@"\*", ".*", StringComparison.Ordinal).Replace(@"\?", ".", StringComparison.Ordinal) + "$";
            return SecurityServices.Any(s => Regex.IsMatch(s, pattern, RegexOptions.CultureInvariant));
        }
        return SecurityServices.Contains(n) || SecurityDisplayWords.Any(w => n.Contains(w, StringComparison.Ordinal));
    }

    /// <summary>A protection-off form on these services: tag it when any is a security service (unknown names: when the
    /// step names one anywhere, as with <c>Get-Service WinDefend | Stop-Service</c>).</summary>
    private void ServicesOff(List<string>? names)
    {
        if (names is null || names.Count == 0)
        {
            if (strings.Any(SecurityService)) Tag(StepTags.Security);
            return;
        }
        if (names.Any(SecurityService)) Tag(StepTags.Security);
    }

    private static readonly GuardSpec ServiceSpec = new(
        "Name|ServiceName|SN:0 DisplayName|DN Include Exclude InputObject ComputerName|cn StartupType|StartMode|SM|ST Status Description Credential Force! NoWait! PassThru!");

    private void Service(GuardCall c)
    {
        Tag(StepTags.Service);
        Admin();
        var b = Bind(c, ServiceSpec);
        var off = c.Key is "stop-service" or "suspend-service";
        if (c.Key == "set-service")
        {
            var startup = Values(b, c.Scope, "StartupType");
            var status = Values(b, c.Scope, "Status");
            off = (b.Has("StartupType") && (startup is null || startup.Any(v => v.Equals("Disabled", StringComparison.OrdinalIgnoreCase))))
                || (b.Has("Status") && (status is null || status.Any(v => v.ToLowerInvariant() is "stopped" or "paused")));
        }
        if (!off) return;
        var names = new List<string>();
        foreach (var n in b.Values("Name", "DisplayName", "InputObject").Concat(b.Extra))
        {
            if (Fold(n, c.Scope) is { } vs) names.AddRange(vs);
            else { Tag(StepTags.Security); return; } // a name that is not constant may be one of them
        }
        if (b.Splat) { Tag(StepTags.Security); return; }
        ServicesOff(names);
    }

    /// <summary>sc.exe: stop, pause, delete, or config start= disabled.</summary>
    private void ScSecurity(List<string?> argv)
    {
        var plain = Plain(argv);
        var verb = Lower(plain.FirstOrDefault());
        var name = plain.ElementAtOrDefault(1);
        var off = verb is "stop" or "pause" or "delete";
        if (verb == "config")
        {
            for (var i = 0; i < argv.Count; i++)
            {
                var a = Lower(argv[i]);
                if (a == "start=disabled" || (a == "start=" && Lower(argv.ElementAtOrDefault(i + 1)) is "disabled" or null)) off = true;
            }
        }
        if (!off) return;
        if (name is null) { if (plain.Count > 1) Tag(StepTags.Security); return; }
        if (SecurityService(name)) Tag(StepTags.Security);
    }

    /// <summary>net stop / net pause.</summary>
    private void NetSecurity(List<string?> argv)
    {
        var plain = Plain(argv);
        if (Lower(plain.FirstOrDefault()) is not ("stop" or "pause") || plain.Count < 2) return;
        var name = plain[1];
        if (name is null || SecurityService(name)) Tag(StepTags.Security);
    }

    /// <summary>Set-MpPreference parameters that switch a Defender protection off when true (with their aliases).</summary>
    private static readonly (string Name, string Alias)[] MpDisable =
    [
        ("DisableRealtimeMonitoring", "drtm"), ("DisableBehaviorMonitoring", "dbm"), ("DisableIOAVProtection", "dioavp"),
        ("DisableOnAccessProtection", "doap"), ("DisableScriptScanning", "dscrptsc"), ("DisableIntrusionPreventionSystem", "dips"),
        ("DisableBlockAtFirstSeen", "dbaf"),
    ];

    /// <summary>Defender exclusions (§21 review B10): a path, extension, process or address Defender stops scanning.</summary>
    private static readonly string[] MpExclusionParams =
        ["ExclusionPath", "ExclusionExtension", "ExclusionProcess", "ExclusionIpAddress", "AttackSurfaceReductionOnlyExclusions"];

    private static bool MpExclusion(PsParameter p) =>
        p.Name.Length >= 3 && MpExclusionParams.Any(x => x.StartsWith(p.Name, StringComparison.OrdinalIgnoreCase));

    /// <summary>Add-MpPreference: an exclusion gets the red security tag.</summary>
    private void MpExclusions(GuardCall c)
    {
        Admin();
        if (c.Ast is null) return;
        if (c.Ast.Elements.Any(e => e is PsVariable { Splatted: true } || e is PsParameter p && MpExclusion(p))) Tag(StepTags.Security);
    }

    private void MpPreference(GuardCall c)
    {
        Admin();
        if (c.Ast is null) return;
        var els = c.Ast.Elements;
        if (els.Any(e => e is PsVariable { Splatted: true })) { Tag(StepTags.Security); return; }
        if (els.Any(e => e is PsParameter p && MpExclusion(p))) Tag(StepTags.Security);
        for (var i = 0; i < els.Count; i++)
        {
            if (els[i] is not PsParameter p) continue;
            var hit = MpDisable.Any(m => m.Alias.Equals(p.Name, StringComparison.OrdinalIgnoreCase)
                || (p.Name.Length >= 8 && m.Name.StartsWith(p.Name, StringComparison.OrdinalIgnoreCase)));
            if (!hit) continue;
            var value = p.Argument ?? (i + 1 < els.Count && els[i + 1] is not PsParameter ? els[i + 1] : null);
            var f = value is null ? "True" : Single(Fold(value, c.Scope));
            if (f is null || !IsFalse(f)) Tag(StepTags.Security);
        }
    }

    private static bool IsFalse(string v) => v.Trim().ToLowerInvariant() is "false" or "0" or "$false";

    /// <summary>Set-NetFirewallProfile -Enabled False (any profile).</summary>
    private void FirewallProfile(GuardCall c)
    {
        if (c.Ast is null) return;
        var els = c.Ast.Elements;
        if (els.Any(e => e is PsVariable { Splatted: true })) { Tag(StepTags.Security); return; }
        for (var i = 0; i < els.Count; i++)
        {
            if (els[i] is not PsParameter p || !(p.Name.Length >= 2 && "Enabled".StartsWith(p.Name, StringComparison.OrdinalIgnoreCase))) continue;
            var value = p.Argument ?? (i + 1 < els.Count && els[i + 1] is not PsParameter ? els[i + 1] : null);
            var f = value is null ? null : Single(Fold(value, c.Scope));
            if (f is null || IsFalse(f)) Tag(StepTags.Security);
        }
    }

    /// <summary>netsh advfirewall set … state off; netsh firewall set opmode disable.</summary>
    private void NetshSecurity(List<string?> words)
    {
        var w = words.Select(x => x?.Replace(" ", "", StringComparison.Ordinal)).ToList();
        if (w.Contains("advfirewall") && w.Contains("set"))
        {
            var i = w.IndexOf("state");
            if (i >= 0 && (i + 1 >= w.Count || w[i + 1] is null or "off")) Tag(StepTags.Security);
            if (w.Contains("state=off")) Tag(StepTags.Security);
        }
        if (w.Contains("firewall") && w.Contains("set") && w.Any(x => x is "opmode" or "mode=disable" or "opmode=disable") && w.Any(x => x is null || (x.Contains("disable", StringComparison.Ordinal))))
            Tag(StepTags.Security);
    }

    /// <summary>Registry values whose "off" setting switches a protection off: key (without the hive, lower case, * = any
    /// one segment), value name, and the values that mean off.</summary>
    private static readonly (string Key, string Name, string[] Off)[] SecurityValues =
    [
        (@"software\microsoft\windows\currentversion\policies\system", "enablelua", ["0"]),
        (@"software\microsoft\windows\currentversion\policies\system", "consentpromptbehavioradmin", ["0"]),
        (@"software\policies\microsoft\windows\system", "enablesmartscreen", ["0"]),
        (@"software\microsoft\windows\currentversion\explorer", "smartscreenenabled", ["off"]),
        (@"software\policies\microsoft\edge", "smartscreenenabled", ["0"]),
        (@"software\microsoft\windows\currentversion\apphost", "enablewebcontentevaluation", ["0"]),
        (@"software\policies\microsoft\windows defender", "disableantispyware", ["1"]),
        (@"software\policies\microsoft\windows defender", "disableantivirus", ["1"]),
        (@"software\policies\microsoft\windows defender\real-time protection", "disablerealtimemonitoring", ["1"]),
        (@"software\policies\microsoft\windows defender\real-time protection", "disablebehaviormonitoring", ["1"]),
        (@"software\policies\microsoft\windows defender\real-time protection", "disableonaccessprotection", ["1"]),
        (@"software\policies\microsoft\windows defender\real-time protection", "disableioavprotection", ["1"]),
        (@"software\policies\microsoft\windows defender\real-time protection", "disablescanonrealtimeenable", ["1"]),
        (@"software\policies\microsoft\windowsfirewall\*", "enablefirewall", ["0"]),
        (@"system\currentcontrolset\services\sharedaccess\parameters\firewallpolicy\*", "enablefirewall", ["0"]),
        (@"system\currentcontrolset\services\*", "start", ["4"]),
    ];

    /// <summary>A registry value written: <paramref name="key"/> as given (any hive spelling), name and data (null: not constant).</summary>
    private void RegistrySecurity(string? key, string? name, string? data)
    {
        if (key is null) return;
        var p = paths.Normalize(key, null);
        if (p.Kind != GuardPathKind.Registry || p.Segments.Count < 2) return;
        var segs = p.Segments.Skip(1).Select(s => s.ToLowerInvariant()).ToList();
        // ControlSet001 and its siblings hold the same services as CurrentControlSet (§21 review B10).
        if (segs.Count > 1 && segs[0] == "system" && Regex.IsMatch(segs[1], "^controlset[0-9]{3}$", RegexOptions.CultureInvariant)) segs[1] = "currentcontrolset";
        foreach (var (k, n, off) in SecurityValues)
        {
            var parts = k.Split('\\');
            if (parts.Length != segs.Count) continue;
            var match = true;
            for (var i = 0; i < parts.Length && match; i++) match = parts[i] == "*" || parts[i] == segs[i];
            if (!match) continue;
            if (n == "start" && !SecurityService(segs[^1])) continue;
            if (name is not null && !name.Equals(n, StringComparison.OrdinalIgnoreCase)) continue;
            if (data is null || off.Contains(NormalizeNumber(data).ToLowerInvariant())) Tag(StepTags.Security);
        }
    }

    /// <summary>0x0, 0x00000004, 004 → their decimal text; other text as it is.</summary>
    private static string NormalizeNumber(string v)
    {
        var s = v.Trim();
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            && long.TryParse(s[2..], System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out var hex))
            return hex.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return long.TryParse(s, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var dec)
            ? dec.ToString(System.Globalization.CultureInfo.InvariantCulture)
            : s;
    }

    private static readonly GuardSpec ItemPropertyValueSpec = new(
        "Path:0 LiteralPath|PSPath|LP Name:1 Value:2 PropertyType|Type InputObject Filter Include Exclude Credential Force! PassThru!");

    /// <summary>Set-ItemProperty / New-ItemProperty: the usual path rules, then the security values.</summary>
    private void ItemPropertyWrite(GuardCall c)
    {
        Targets(c, ItemPropertySpec, Use.Write, "Path", "LiteralPath");
        var b = Bind(c, ItemPropertyValueSpec);
        var keys = Values(b, c.Scope, "Path", "LiteralPath");
        var names = Values(b, c.Scope, "Name");
        var values = Values(b, c.Scope, "Value");
        var data = values is null ? null : Single(values);
        if (keys is null)
        {
            // An unknown key: only the value name can tell (EnableLUA = 0 under any key is still suspect).
            foreach (var n in names ?? [])
                foreach (var s in SecurityValues)
                    if (s.Name != "start" && s.Name.Equals(n, StringComparison.OrdinalIgnoreCase)
                        && (data is null || s.Off.Contains(NormalizeNumber(data).ToLowerInvariant())))
                        Tag(StepTags.Security);
            return;
        }
        foreach (var key in keys)
        {
            if (names is null) RegistrySecurity(key, null, data);
            else foreach (var n in names) RegistrySecurity(key, n, data);
            // S-2: a value Windows starts later (Run, RunOnce, Winlogon Shell, an IFEO Debugger).
            var kp = paths.Normalize(key, null);
            if (names is null ? StepGuardPaths.AutostartValue(kp, null) : names.Any(n => StepGuardPaths.AutostartValue(kp, n)))
                AutostartWrite(data, known: data is not null && !b.Splat);
        }
    }

    /// <summary>reg add &lt;key&gt; /v &lt;name&gt; /d &lt;data&gt;: without /d a DWORD is written as 0.</summary>
    private void RegAddSecurity(List<string?> argv, string key)
    {
        if (Has(argv, "ve")) return;
        var name = Has(argv, "v") ? After(argv, "v") : null;
        if (Has(argv, "v") && name is null) { RegistrySecurity(key, null, null); return; }
        if (name is null) return;
        var data = Has(argv, "d") ? After(argv, "d") : "0";
        RegistrySecurity(key, name, data);
    }

    /// <summary>S-2: reg add of a value Windows starts later (Run, RunOnce, Winlogon Shell, an IFEO Debugger).</summary>
    private void RegAddAutostart(List<string?> argv, string key)
    {
        if (!Has(argv, "v", "ve")) return; // the key alone: no value is written
        var name = Has(argv, "ve") ? "" : After(argv, "v");
        if (!StepGuardPaths.AutostartValue(paths.Normalize(key, null), name)) return;
        var data = Has(argv, "d") ? After(argv, "d") : "";
        AutostartWrite(data, known: data is not null);
    }
}
