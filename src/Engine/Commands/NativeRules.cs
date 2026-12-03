using System.Globalization;
using System.Text.RegularExpressions;

namespace OptimizationTool.Engine.Commands;

/// <summary>
/// The read-only forms of the native tools (readonly-commands.md §2b, §3, §6), checked on the exact argv the host will pass.
/// Exact forms only: abbreviations, remote targets (<c>/s</c>, <c>-r</c>, <c>/computer:</c>), report files and endless
/// intervals are refused. A rule returns whether the form needs administrator rights, or throws a <see cref="Refusal"/>.
/// </summary>
internal static class NativeRules
{
    public delegate bool Rule(IReadOnlyList<string> argv);

    /// <summary>Tool file name → rule (returns NeedsAdmin).</summary>
    public static readonly IReadOnlyDictionary<string, Rule> Tools = new Dictionary<string, Rule>(StringComparer.OrdinalIgnoreCase)
    {
        ["ipconfig.exe"] = Ipconfig,
        ["netsh.exe"] = Netsh,
        ["ping.exe"] = Ping,
        ["tracert.exe"] = a => Trace(a, ["d", "4", "6"], ["h", "w"]),
        ["pathping.exe"] = a => Trace(a, ["n", "4", "6"], ["h", "w", "q"]),
        ["nslookup.exe"] = Nslookup,
        ["arp.exe"] = Arp,
        ["route.exe"] = Route,
        ["getmac.exe"] = a => Options(a, ["v", "nh"], ["fo"], fo: true),
        ["netstat.exe"] = Netstat,
        ["driverquery.exe"] = a => Options(a, ["v", "si", "nh"], ["fo"], fo: true),
        ["pnputil.exe"] = Pnputil,
        ["systeminfo.exe"] = a => Options(a, ["nh"], ["fo"], fo: true),
        ["tasklist.exe"] = Tasklist,
        ["sc.exe"] = Sc,
        ["schtasks.exe"] = Schtasks,
        ["powercfg.exe"] = Powercfg,
        ["dism.exe"] = Dism,
        ["sfc.exe"] = Sfc,
        ["wevtutil.exe"] = Wevtutil,
        ["fsutil.exe"] = Fsutil,
        ["bcdedit.exe"] = Bcdedit,
        ["reg.exe"] = Reg,
        ["whoami.exe"] = a => Options(a, ["user", "groups", "priv", "all", "upn", "fqdn", "logonid", "nh"], ["fo"], fo: true),
        ["where.exe"] = Where,
        ["chkdsk.exe"] = Chkdsk,
        ["manage-bde.exe"] = ManageBde,
        ["vssadmin.exe"] = Vssadmin,
        ["w32tm.exe"] = W32tm,
        ["gpresult.exe"] = Gpresult,
        ["tzutil.exe"] = a => a.Count == 1 && Opt(a[0]) is "g" or "l" ? false : throw No(a),
        ["nvidia-smi.exe"] = NvidiaSmi,
    };

    private static Refusal No(IReadOnlyList<string> argv, string? detail = null) =>
        new(CommandReasons.NativeArgument, detail ?? (argv.Count == 0 ? "" : string.Join(' ', argv)));

    /// <summary>An option's name, lowercased, without its <c>/</c> or <c>-</c>; null when not an option.</summary>
    private static string? Opt(string a) => a.Length > 1 && (a[0] == '/' || a[0] == '-') ? a[1..].ToLowerInvariant() : null;

    private static bool IsOpt(string a) => a.Length > 0 && (a[0] == '/' || a[0] == '-');

    private static int Number(IReadOnlyList<string> argv, int i, int min, int max) =>
        i < argv.Count && int.TryParse(argv[i], NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n >= min && n <= max ? n : throw No(argv);

    private static readonly string[] Formats = ["csv", "table", "list"];

    /// <summary>Only the given flags and value options (each value a plain word); <c>/fo</c> takes csv|table|list.</summary>
    private static bool Options(IReadOnlyList<string> argv, string[] flags, string[] valued, bool fo = false)
    {
        for (var i = 0; i < argv.Count; i++)
        {
            var o = Opt(argv[i]) ?? throw No(argv);
            if (flags.Contains(o)) continue;
            if (!valued.Contains(o) || i + 1 >= argv.Count || IsOpt(argv[i + 1])) throw No(argv);
            i++;
            if (fo && o == "fo" && !Formats.Contains(argv[i].ToLowerInvariant())) throw No(argv);
        }
        return false;
    }

    private static bool Ipconfig(IReadOnlyList<string> argv)
    {
        var opts = argv.Select(a => Opt(a) ?? throw No(argv)).ToList();
        if (opts.Contains("displaydns")) throw new Refusal(CommandReasons.Secret, "/displaydns");
        var form = string.Join(' ', opts);
        return form is "" or "all" or "allcompartments" or "allcompartments all" ? false : throw No(argv);
    }

    private static readonly HashSet<string> NetshContexts =
    [
        "interface", "interface ipv4", "interface ipv6", "interface ip", "interface tcp", "interface teredo", "interface portproxy",
        "interface httpstunnel", "interface isatap", "interface 6to4", "advfirewall", "advfirewall firewall", "wlan", "winhttp", "http",
        "winsock", "lan", "mbn", "namespace", "bridge",
    ];

    private static readonly Dictionary<string, string[]> NetshSubjects = new()
    {
        ["wlan"] = ["interfaces", "drivers", "networks", "profiles", "profile", "settings", "capabilities", "wirelesscapabilities"],
        ["advfirewall"] = ["allprofiles", "currentprofile", "domainprofile", "privateprofile", "publicprofile", "global", "store"],
        ["advfirewall firewall"] = ["rule"],
        ["winhttp"] = ["proxy"],
        ["http"] = ["servicestate", "urlacl", "sslcert", "iplisten", "timeout", "cachestate", "setting"],
        ["winsock"] = ["catalog"],
    };

    private static readonly HashSet<string> NetshVerbs =
    [
        "set", "add", "delete", "del", "reset", "import", "export", "dump", "exec", "install", "uninstall", "connect", "disconnect",
        "start", "stop", "flush", "trace", "renew", "release", "show",
    ];

    private static readonly Regex Word = new(@"^[a-z0-9_.\-]+$", RegexOptions.CultureInvariant);
    private static readonly Regex KeyValue = new(@"^[a-z0-9_.\-]+=", RegexOptions.CultureInvariant);

    private static bool Netsh(IReadOnlyList<string> argv)
    {
        var t = argv.Select(a => a.ToLowerInvariant()).ToList();
        if (t.Count == 0 || t.Any(IsOpt)) throw No(argv); // no args = interactive; -r/-u/-p/-f/-c are global options
        if (t.Any(a => a.StartsWith("key=", StringComparison.Ordinal))) throw new Refusal(CommandReasons.Secret, "key=");
        var show = t.IndexOf("show");
        if (show < 1 || show + 1 >= t.Count) throw No(argv);
        var context = string.Join(' ', t.Take(show));
        if (!NetshContexts.Contains(context)) throw No(argv);
        var subject = t[show + 1];
        if (subject == "wlanreport") throw new Refusal(CommandReasons.SideEffect, "wlanreport");
        if (!Word.IsMatch(subject) || NetshVerbs.Contains(subject)) throw No(argv);
        if (NetshSubjects.TryGetValue(context, out var subjects) && !subjects.Contains(subject)) throw No(argv);
        // A Wi-Fi profile: tags from an allowlist only (§21 review A4). netsh takes tags untagged by position and may take
        // them shortened, so "show profile Home clear" or "k=clear" could reach the key; only name= and interface= pass.
        if (context == "wlan" && subject is "profile" or "profiles")
        {
            foreach (var a in t.Skip(show + 2))
                if (!(a.StartsWith("name=", StringComparison.Ordinal) || a.StartsWith("interface=", StringComparison.Ordinal)))
                    throw new Refusal(CommandReasons.Secret, a.Contains('=') ? a[..(a.IndexOf('=') + 1)] : "untagged");
        }
        foreach (var a in t.Skip(show + 2))
            if (!(KeyValue.IsMatch(a) || Word.IsMatch(a)) || NetshVerbs.Contains(a)) throw No(argv);
        return false;
    }

    private static bool Ping(IReadOnlyList<string> argv)
    {
        var target = 0;
        for (var i = 0; i < argv.Count; i++)
        {
            switch (Opt(argv[i]))
            {
                case "n": Number(argv, ++i, 1, 4); break;
                case "w": Number(argv, ++i, 1, 10000); break;
                case "l": Number(argv, ++i, 0, 1472); break;
                case "4" or "6": break;
                case null when !IsOpt(argv[i]): target++; break;
                default: throw No(argv, argv[i]); // -t (endless), -S (source), -R, -s, -j, -k, -f, -v, -p …
            }
        }
        return target == 1 ? false : throw No(argv);
    }

    private static bool Trace(IReadOnlyList<string> argv, string[] flags, string[] valued)
    {
        var target = 0;
        for (var i = 0; i < argv.Count; i++)
        {
            var o = Opt(argv[i]);
            if (o is null && !IsOpt(argv[i])) { target++; continue; }
            if (o is not null && flags.Contains(o)) continue;
            if (o is not null && valued.Contains(o)) { Number(argv, ++i, 1, o == "h" ? 30 : o == "q" ? 100 : 10000); continue; }
            throw No(argv, argv[i]);
        }
        return target == 1 ? false : throw No(argv);
    }

    private static readonly string[] NslookupOptions = ["type", "querytype", "q", "timeout", "retry", "port", "vc", "novc"];

    private static bool Nslookup(IReadOnlyList<string> argv)
    {
        var plain = new List<string>();
        foreach (var a in argv)
        {
            if (a.StartsWith('-'))
            {
                if (a == "-") throw No(argv); // "nslookup - server" is interactive
                var name = a[1..].Split('=')[0].ToLowerInvariant();
                if (!NslookupOptions.Contains(name)) throw No(argv, a);
                continue;
            }
            plain.Add(a);
        }
        // No name means an interactive prompt that never returns.
        return plain.Count is 1 or 2 ? false : throw No(argv);
    }

    private static bool Arp(IReadOnlyList<string> argv)
    {
        if (argv.Count == 0 || Opt(argv[0]) is not ("a" or "g")) throw No(argv);
        var addr = 0;
        for (var i = 1; i < argv.Count; i++)
        {
            var o = Opt(argv[i]);
            if (o == "v") continue;
            if (o == "n" && i + 1 < argv.Count && !IsOpt(argv[i + 1])) { i++; continue; }
            if (o is null && !IsOpt(argv[i]) && addr++ == 0) continue;
            throw No(argv);
        }
        return false;
    }

    private static bool Route(IReadOnlyList<string> argv)
    {
        var form = string.Join(' ', argv.Select(a => a.ToLowerInvariant()));
        return form is "print" or "print -4" or "print -6" or "-4 print" or "-6 print" ? false : throw No(argv);
    }

    private static readonly string[] Protocols = ["tcp", "udp", "tcpv6", "udpv6", "ip", "ipv6", "icmp", "icmpv6"];

    private static bool Netstat(IReadOnlyList<string> argv)
    {
        var admin = false;
        for (var i = 0; i < argv.Count; i++)
        {
            var o = Opt(argv[i]);
            if (o is null) throw No(argv, argv[i]); // a bare number is an interval: it never ends
            if (o == "p") { if (i + 1 >= argv.Count || !Protocols.Contains(argv[++i].ToLowerInvariant())) throw No(argv); continue; }
            if (o.Length == 0 || o.Any(c => !"anoesrqxftyb".Contains(c))) throw No(argv, argv[i]);
            if (o.Contains('b')) admin = true;
        }
        return admin;
    }

    private static readonly string[] PnpEnum = ["enum-drivers", "enum-devices", "enum-interfaces", "enum-classes", "enum-containers"];

    private static readonly string[] PnpFilters =
    [
        "problem", "class", "connected", "disconnected", "instanceid", "deviceids", "deviceid", "relations", "drivers", "stack",
        "interfaces", "properties", "resources", "ids", "services", "bus", "containerid", "files", "deleted", "enabled", "disabled",
        "format", "classes", "devices", "all", "present",
    ];

    private static bool Pnputil(IReadOnlyList<string> argv)
    {
        if (argv.Count == 0 || !PnpEnum.Contains(Opt(argv[0]) ?? "")) throw No(argv);
        foreach (var a in argv.Skip(1))
        {
            var o = Opt(a);
            if (o is null) continue; // a filter's value
            if (!PnpFilters.Contains(o)) throw No(argv, a);
        }
        return false;
    }

    private static bool Tasklist(IReadOnlyList<string> argv)
    {
        for (var i = 0; i < argv.Count; i++)
        {
            switch (Opt(argv[i]))
            {
                case "v": throw new Refusal(CommandReasons.Secret, "/v"); // window titles: documents, browser tabs
                case "svc" or "nh" or "apps": break;
                case "m": if (i + 1 < argv.Count && !IsOpt(argv[i + 1])) i++; break;
                case "fi": if (i + 1 >= argv.Count) throw No(argv); i++; break;
                case "fo": if (i + 1 >= argv.Count || !Formats.Contains(argv[++i].ToLowerInvariant())) throw No(argv); break;
                default: throw No(argv, argv[i]); // /s /u /p remote
            }
        }
        return false;
    }

    private static readonly string[] ScReads =
    [
        "query", "queryex", "qc", "qdescription", "qfailure", "qtriggerinfo", "qprivs", "qsidtype", "sdshow", "getdisplayname",
        "getkeyname", "enumdepend",
    ];

    private static bool Sc(IReadOnlyList<string> argv)
    {
        if (argv.Count == 0 || !ScReads.Contains(argv[0].ToLowerInvariant())) throw No(argv);
        // The rest are a service name and query options (type= state= bufsize= ri= group=); \\server is refused everywhere.
        return argv.Skip(1).Any(a => ScReads.Contains(a.ToLowerInvariant())) ? throw No(argv) : false;
    }

    private static bool Schtasks(IReadOnlyList<string> argv)
    {
        if (argv.Count == 0 || Opt(argv[0]) != "query") throw No(argv);
        for (var i = 1; i < argv.Count; i++)
        {
            switch (Opt(argv[i]))
            {
                case "v" or "nh" or "hresult": break;
                case "fo": if (i + 1 >= argv.Count || !Formats.Contains(argv[++i].ToLowerInvariant())) throw No(argv); break;
                case "tn": if (i + 1 >= argv.Count) throw No(argv); i++; break;
                case "xml": if (i + 1 < argv.Count && !IsOpt(argv[i + 1])) i++; break;
                default: throw No(argv, argv[i]); // /s /u /p remote; every changing command
            }
        }
        return false;
    }

    private static readonly string[] PowercfgReads =
        ["list", "l", "query", "q", "a", "availablesleepstates", "getactivescheme", "devicequery", "lastwake", "waketimers", "requests"];

    private static bool Powercfg(IReadOnlyList<string> argv)
    {
        if (argv.Count == 0) throw No(argv);
        var op = Opt(argv[0]);
        if (op is null || !PowercfgReads.Contains(op)) throw No(argv); // report writers (/batteryreport, /energy …) and changes
        if (argv.Skip(1).Any(IsOpt)) throw No(argv);
        return op == "requests";
    }

    private static readonly string[] DismReads =
    [
        "get-features", "get-featureinfo", "get-packages", "get-packageinfo", "get-drivers", "get-driverinfo", "get-capabilities",
        "get-capabilityinfo", "get-currentedition", "get-targeteditions", "get-intl",
    ];

    private static readonly string[] DismValued = ["featurename", "packagename", "driver", "capabilityname", "format"];

    private static bool Dism(IReadOnlyList<string> argv)
    {
        var opts = argv.Select(a => Opt(a) ?? throw No(argv)).ToList();
        if (!opts.Contains("online")) throw No(argv);
        var ops = 0;
        foreach (var o in opts)
        {
            if (o == "online" || o == "english" || o == "all") continue;
            if (DismReads.Contains(o)) { ops++; continue; }
            if (o == "cleanup-image") { ops++; continue; }
            if (o is "checkhealth" or "scanhealth") { if (!opts.Contains("cleanup-image")) throw No(argv); continue; }
            var colon = o.IndexOf(':');
            if (colon > 0 && DismValued.Contains(o[..colon]))
            {
                if (o[..colon] == "format" && o[(colon + 1)..] is not ("table" or "list")) throw No(argv);
                continue;
            }
            throw No(argv, "/" + o); // /restorehealth, /logpath, /image:, /scratchdir …
        }
        if (ops != 1) throw No(argv);
        if (opts.Contains("cleanup-image") && !opts.Any(o => o is "checkhealth" or "scanhealth")) throw No(argv);
        return true;
    }

    private static bool Sfc(IReadOnlyList<string> argv)
    {
        if (argv.Count != 1) throw No(argv);
        var o = Opt(argv[0]) ?? throw No(argv);
        return o == "verifyonly" || (o.StartsWith("verifyfile=", StringComparison.Ordinal) && o.Length > "verifyfile=".Length) ? true : throw No(argv);
    }

    private static bool Wevtutil(IReadOnlyList<string> argv)
    {
        if (argv.Count == 0) throw No(argv);
        var cmd = argv[0].ToLowerInvariant();
        var rest = argv.Skip(1).ToList();
        var plain = rest.Where(a => !IsOpt(a)).ToList();
        var opts = rest.Where(IsOpt).Select(a => Opt(a)!).ToList();
        string Name(string o) => o.Split(':')[0];
        switch (cmd)
        {
            case "el" or "enum-logs":
                if (rest.Count != 0) throw No(argv);
                return false;
            case "gl" or "get-log" or "gli" or "get-loginfo":
                if (plain.Count != 1 || opts.Any(o => Name(o) is not "f" and not "format")) throw No(argv);
                return false;
            case "gp" or "get-publisher":
                if (plain.Count != 1 || opts.Any(o => Name(o) is not ("ge" or "getevents" or "gm" or "getmessage" or "f" or "format"))) throw No(argv);
                return false;
            case "qe" or "query-events":
                if (plain.Count != 1) throw No(argv);
                var log = plain[0];
                if (Events.IsPowerShellLog(log)) throw new Refusal(CommandReasons.Secret, log);
                var count = false;
                foreach (var o in opts)
                {
                    var colon = o.IndexOf(':');
                    var (n, v) = colon < 0 ? (o, "") : (o[..colon], o[(colon + 1)..]);
                    switch (n)
                    {
                        case "c" or "count":
                            if (!int.TryParse(v, NumberStyles.None, CultureInfo.InvariantCulture, out var c) || c < 1 || c > 200) throw No(argv);
                            count = true;
                            break;
                        case "rd" or "reversedirection": if (v is not ("true" or "false")) throw No(argv); break;
                        case "f" or "format": if (v is not ("text" or "xml" or "renderedxml")) throw No(argv); break;
                        case "q" or "query" or "e" or "element" or "l" or "locale": break;
                        default: throw No(argv, "/" + o); // /lf (a log file), /sq, /bm, /sbm (writes), /r /u /p /a remote
                    }
                }
                if (!count) throw new Refusal(CommandReasons.MissingParameter, "/c");
                return log.Equals("Security", StringComparison.OrdinalIgnoreCase);
            default:
                throw No(argv); // sl, cl (clears a log), epl (writes), al, im, um
        }
    }

    private static readonly Regex Volume = new(@"^[a-z]:\\?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static bool Fsutil(IReadOnlyList<string> argv)
    {
        var t = argv.Select(a => a.ToLowerInvariant()).ToList();
        string Form(int n) => string.Join(' ', t.Take(n));
        bool Vol(int i) => t.Count == i + 1 && Volume.IsMatch(t[i]);
        // Admin marks checked as a normal user (researcher, §21 end answers): volumeinfo, diskfree, sectorinfo, statistics
        // and 8dot3name query fail with error 5; drives and behavior query work.
        if (t.Count == 2 && Form(2) == "fsinfo drives") return false;
        if (t.Count >= 2 && Form(2) is "fsinfo volumeinfo" && Vol(2)) return true;
        if (t.Count >= 2 && Form(2) is "fsinfo ntfsinfo" or "fsinfo sectorinfo" or "fsinfo statistics" && Vol(2)) return true;
        if (t.Count >= 2 && Form(2) is "dirty query" or "quota query" && Vol(2)) return true;
        if (t.Count >= 2 && Form(2) is "volume diskfree" && Vol(2)) return true;
        if (t.Count == 3 && Form(2) == "behavior query" && Word.IsMatch(t[2])) return false;
        if (t.Count == 3 && Form(2) == "8dot3name query" && Volume.IsMatch(t[2])) return true;
        throw No(argv);
    }

    private static readonly string[] BcdTypes = ["all", "active", "firmware", "bootapp", "bootmgr", "osloader", "resume", "inherit"];
    private static readonly Regex BcdId = new(@"^\{[a-z0-9\-]+\}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static bool Bcdedit(IReadOnlyList<string> argv)
    {
        var t = argv.Select(a => a.ToLowerInvariant()).ToList();
        if (!t.Contains("/enum")) throw No(argv);
        var types = 0;
        foreach (var a in t)
        {
            if (a is "/enum" or "/v") continue;
            if ((BcdTypes.Contains(a) || BcdId.IsMatch(a)) && types++ == 0) continue;
            throw No(argv, a); // /store <file>, every changing command
        }
        return true;
    }

    private static bool Reg(IReadOnlyList<string> argv)
    {
        if (argv.Count < 2 || !argv[0].Equals("query", StringComparison.OrdinalIgnoreCase)) throw No(argv);
        var key = Paths.RegistryKey(argv[1], "key");
        var names = new List<string>();
        var lists = true;
        var recurse = false;
        for (var i = 2; i < argv.Count; i++)
        {
            switch (Opt(argv[i]))
            {
                case "v": if (i + 1 >= argv.Count) throw No(argv); names.Add(argv[++i]); lists = false; break;
                case "ve": lists = false; names.Add("(default)"); break;
                case "s": recurse = true; break;
                case "f" or "t" or "se": if (i + 1 >= argv.Count) throw No(argv); i++; break;
                case "k" or "d" or "c" or "e" or "z" or "reg:32" or "reg:64": break;
                default: throw No(argv, argv[i]);
            }
        }
        Paths.RegistryRule(key, "reg", names, "key", listsValues: lists || recurse);
        return false;
    }

    private static bool Where(IReadOnlyList<string> argv)
    {
        var patterns = 0;
        for (var i = 0; i < argv.Count; i++)
        {
            switch (Opt(argv[i]))
            {
                case "r": if (i + 1 >= argv.Count) throw No(argv); i++; break;
                case "q" or "f" or "t": break;
                case null when !IsOpt(argv[i]): patterns++; break;
                default: throw No(argv, argv[i]);
            }
        }
        return patterns > 0 ? false : throw No(argv);
    }

    private static bool Chkdsk(IReadOnlyList<string> argv)
    {
        var t = argv.Select(a => a.ToLowerInvariant()).ToList();
        var ok = t.Count switch
        {
            0 => true,
            1 => Volume.IsMatch(t[0]) || t[0] == "/scan",
            2 => Volume.IsMatch(t[0]) && t[1] == "/scan",
            _ => false,
        };
        return ok ? true : throw No(argv); // /f /r /x /b /spotfix … change the disk
    }

    private static bool ManageBde(IReadOnlyList<string> argv)
    {
        if (argv.Any(a => Opt(a) is "protectors")) throw new Refusal(CommandReasons.Secret, "-protectors"); // prints the recovery password
        if (argv.Count is < 1 or > 2 || Opt(argv[0]) != "status") throw No(argv);
        if (argv.Count == 2 && !Volume.IsMatch(argv[1])) throw No(argv);
        return true;
    }

    private static readonly string[] VssLists = ["shadows", "shadowstorage", "writers", "providers", "volumes"];

    private static bool Vssadmin(IReadOnlyList<string> argv)
    {
        if (argv.Count < 2 || !argv[0].Equals("list", StringComparison.OrdinalIgnoreCase) || !VssLists.Contains(argv[1].ToLowerInvariant())) throw No(argv);
        foreach (var a in argv.Skip(2))
        {
            var o = Opt(a) ?? throw No(argv);
            if (!(o.StartsWith("for=", StringComparison.Ordinal) || o.StartsWith("on=", StringComparison.Ordinal)
                || o.StartsWith("shadow=", StringComparison.Ordinal) || o.StartsWith("set=", StringComparison.Ordinal)))
                throw No(argv, a);
        }
        return true;
    }

    private static bool W32tm(IReadOnlyList<string> argv)
    {
        var t = argv.Select(a => Opt(a) ?? throw No(argv)).ToList();
        if (t.Count == 1 && t[0] == "tz") return false;
        if (t.Count is 2 or 3 && t[0] == "query" && t[1] is "status" or "peers" or "configuration" or "source" && (t.Count == 2 || t[2] == "verbose")) return false;
        throw No(argv); // /resync, /config, /register, /stripchart (sends traffic, loops), /computer: (remote)
    }

    private static bool Gpresult(IReadOnlyList<string> argv)
    {
        var report = 0;
        var admin = false;
        for (var i = 0; i < argv.Count; i++)
        {
            switch (Opt(argv[i]))
            {
                case "r" or "v" or "z": report++; break;
                case "scope":
                    if (i + 1 >= argv.Count) throw No(argv);
                    var s = argv[++i].ToLowerInvariant();
                    if (s == "computer") admin = true;
                    else if (s != "user") throw No(argv);
                    break;
                default: throw No(argv, argv[i]); // /h and /x write files; /s /u /p remote
            }
        }
        return report == 1 ? admin : throw No(argv);
    }

    private static bool NvidiaSmi(IReadOnlyList<string> argv)
    {
        var query = false;
        for (var i = 0; i < argv.Count; i++)
        {
            var a = argv[i];
            var lower = a.ToLowerInvariant();
            if (lower is "-q" or "--query" or "-x" or "--xml-format") { query = true; continue; }
            if (a is "-L" || lower == "--list-gpus") { query = true; continue; }
            if (lower.StartsWith("--query-gpu=", StringComparison.Ordinal) || lower.StartsWith("--format=", StringComparison.Ordinal)
                || lower.StartsWith("--display=", StringComparison.Ordinal) || lower.StartsWith("--id=", StringComparison.Ordinal))
            {
                if (lower.StartsWith("--query-gpu=", StringComparison.Ordinal)) query = true;
                continue;
            }
            if (lower is "-d" or "-i" && i + 1 < argv.Count && !IsOpt(argv[i + 1])) { i++; continue; }
            throw No(argv, a); // -pl, -lgc, -ac, -pm … hardware tuning
        }
        return query ? false : throw No(argv);
    }
}
