using System.Text.RegularExpressions;
using OptimizationTool.Engine.Actions.Scripts;
using OptimizationTool.Engine.Commands;

namespace OptimizationTool.Tests.Commands;

/// <summary>
/// The free-text output filter and the placeholder map (contracts/m9-ai-powers.md §21.5, §21.9 decision 1, §21.11 item 3).
/// Every fixture is text written here by hand in the shape Windows prints it; nothing runs a command.
/// </summary>
public class OutputFilterTests
{
    private static readonly CommandOutputFilter F = CommandOutputFilter.Instance;
    private static readonly OutputCaps Caps = OutputCaps.Default;

    /// <summary>The PC's own adapters: Wi-Fi A4-C3-F0-11-22-33 and Ethernet 00-E0-4C-68-00-01.</summary>
    private static readonly string[] OwnMacs = ["A4-C3-F0-11-22-33", "00e0.4c68.0001"];

    /// <summary>User Jamie, PC DESKTOP-JAMIE7, domain CONTOSO, profile C:\Users\jamie, own adapters <see cref="OwnMacs"/>.</summary>
    private static readonly PlaceholderMap Jamie = PlaceholderMap.Create(["Jamie"], ["DESKTOP-JAMIE7"], ["CONTOSO"], @"C:\Users\jamie", OwnMacs);

    private static FilteredOutput Run(string raw, PlaceholderMap? map = null) => F.Filter(raw, map ?? Jamie, Caps);

    private static string Text(string raw, PlaceholderMap? map = null) => Run(raw, map).Text;

    // ------------------------------------------------------------------ fixtures

    private const string IpconfigAll = """
        Windows IP Configuration

           Host Name . . . . . . . . . . . . : DESKTOP-JAMIE7
           Primary Dns Suffix  . . . . . . . :
           Node Type . . . . . . . . . . . . : Hybrid
           IP Routing Enabled. . . . . . . . : No
           WINS Proxy Enabled. . . . . . . . : No
           DNS Suffix Search List. . . . . . : home.lan

        Wireless LAN adapter Wi-Fi:

           Connection-specific DNS Suffix  . : home.lan
           Description . . . . . . . . . . . : Intel(R) Wi-Fi 6 AX201 160MHz
           Physical Address. . . . . . . . . : A4-C3-F0-11-22-33
           DHCP Enabled. . . . . . . . . . . : Yes
           Autoconfiguration Enabled . . . . : Yes
           Link-local IPv6 Address . . . . . : fe80::1c2d:3e4f:5a6b:7c8d%12(Preferred)
           IPv6 Address. . . . . . . . . . . : 2001:db8:85a3::8a2e:370:7334(Preferred)
           IPv4 Address. . . . . . . . . . . : 192.168.1.23(Preferred)
           Subnet Mask . . . . . . . . . . . : 255.255.255.0
           Lease Obtained. . . . . . . . . . : Monday, 30 November 2026 08:12:44
           Default Gateway . . . . . . . . . : 192.168.1.1
           DHCP Server . . . . . . . . . . . : 192.168.1.1
           DHCPv6 IAID . . . . . . . . . . . : 61129712
           DHCPv6 Client DUID. . . . . . . . : 00-01-00-01-2C-5E-8A-11-A4-C3-F0-11-22-33
           DNS Servers . . . . . . . . . . . : 192.168.1.1
                                               8.8.8.8
           NetBIOS over Tcpip. . . . . . . . : Enabled

        Ethernet adapter Ethernet:

           Media State . . . . . . . . . . . : Media disconnected
           Description . . . . . . . . . . . : Realtek PCIe GbE Family Controller
           Physical Address. . . . . . . . . : 00-E0-4C-68-00-01
        """;

    private const string NetAdapterList = """
        Name                       : Wi-Fi
        InterfaceDescription       : Intel(R) Wi-Fi 6 AX201 160MHz
        InterfaceIndex             : 12
        MacAddress                 : A4-C3-F0-11-22-33
        MediaType                  : Native 802.11
        PhysicalMediaType          : Native 802.11
        InterfaceOperationalStatus : Up
        AdminStatus                : Up
        LinkSpeed(Gbps)            : 1.2
        MediaConnectionState       : Connected
        ConnectorPresent           : True
        DriverInformation          : Driver Date 2023-05-12 Version 22.200.0.6 NDIS 6.84
        DriverFileName             : Netwtw10.sys
        InterfaceGuid              : {3F1A2B4C-5D6E-4F70-8192-A3B4C5D6E7F8}
        PnPDeviceID                : PCI\VEN_8086&DEV_A0F0&SUBSYS_00748086&REV_20\3&11583659&0&A3
        PermanentAddress           : A4C3F0112233
        SystemName                 : DESKTOP-JAMIE7
        """;

    private const string PnputilDrivers = """
        Microsoft PnP Utility

        Published Name:     oem12.inf
        Original Name:      netwtw10.inf
        Provider Name:      Intel
        Class Name:         Network adapters
        Class GUID:         {4d36e972-e325-11ce-bfc1-08002be10318}
        Driver Version:     05/12/2023 22.200.0.6
        Signer Name:        Microsoft Windows Hardware Compatibility Publisher

        Published Name:     oem3.inf
        Original Name:      rt640x64.inf
        Provider Name:      Realtek
        Class Name:         Network adapters
        Class GUID:         {4d36e972-e325-11ce-bfc1-08002be10318}
        Driver Version:     01/04/2024 10.68.1003.2024
        Signer Name:        Microsoft Windows Hardware Compatibility Publisher
        """;

    private const string WlanInterfaces = """
        There is 1 interface on the system:

            Name                   : Wi-Fi
            Description            : Intel(R) Wi-Fi 6 AX201 160MHz
            GUID                   : 3f1a2b4c-5d6e-4f70-8192-a3b4c5d6e7f8
            Physical address       : a4:c3:f0:11:22:33
            Interface type         : Primary
            State                  : connected
            SSID                   : HomeNet-5G
            AP BSSID               : 9c:53:22:aa:bb:cc
            Band                   : 5 GHz
            Network type           : Infrastructure
            Radio type             : 802.11ax
            Authentication         : WPA2-Personal
            Cipher                 : CCMP
            Connection mode        : Auto Connect
            Channel                : 36
            Receive rate (Mbps)    : 1201
            Transmit rate (Mbps)   : 1201
            Signal                 : 92%
            Profile                : HomeNet-5G

            Hosted network status  : Not available
        """;

    private const string WlanProfileKeyClear = """
        Profile HomeNet-5G on interface Wi-Fi:
        =======================================================================

        Applied: All User Profile

        Profile information
        -------------------
            Version                : 1
            Type                   : Wireless LAN
            Name                   : HomeNet-5G
            Control options        :
                Connection mode    : Connect automatically
                Network broadcast  : Connect only if this network is broadcasting
                AutoSwitch         : Do not switch to other networks

        Connectivity settings
        ---------------------
            Number of SSIDs        : 1
            SSID name              : "HomeNet-5G"
            Network type           : Infrastructure
            Radio type             : [ Any Radio Type ]

        Security settings
        -----------------
            Authentication         : WPA2-Personal
            Cipher                 : CCMP
            Security key           : Present
            Key Content            : correct horse battery staple
        """;

    private const string Bios = """
        SMBIOSBIOSVersion : N2ZET41W (1.24 )
        Manufacturer      : LENOVO
        Name              : N2ZET41W (1.24 )
        SerialNumber      : PF2ABCDE
        Version           : LENOVO - 1240
        """;

    private const string ComputerInfo = """
        WindowsBuildLabEx                                       : 26100.1.amd64fre.ge_release.240331-1435
        WindowsCurrentVersion                                   : 6.3
        WindowsEditionId                                        : Professional
        WindowsInstallationType                                 : Client
        WindowsProductId                                        : 00330-80000-00000-AA123
        WindowsProductName                                      : Windows 10 Pro
        WindowsRegisteredOrganization                           :
        WindowsRegisteredOwner                                  : jamie@outlook.com
        WindowsSystemRoot                                       : C:\WINDOWS
        BiosManufacturer                                        : LENOVO
        BiosSeralNumber                                         : PF2ABCDE
        BiosSMBIOSBIOSVersion                                   : N2ZET41W (1.24 )
        CsDNSHostName                                           : DESKTOP-JAMIE7
        CsDomain                                                : WORKGROUP
        CsName                                                  : DESKTOP-JAMIE7
        CsUserName                                              : DESKTOP-JAMIE7\jamie
        CsPrimaryOwnerName                                      : jamie@outlook.com
        LogonServer                                             : \\DESKTOP-JAMIE7
        OsSerialNumber                                          : 00330-80000-00000-AA123
        OsLocale                                                : en-US
        TimeZone                                                : (UTC+01:00) Amsterdam, Berlin, Bern, Rome, Stockholm, Vienna
        """;

    // ------------------------------------------------------------------ realistic output

    [Fact]
    public void Ipconfig_all_keeps_every_address_and_hides_the_pc_name()
    {
        var r = Run(IpconfigAll);
        Assert.Contains("Host Name . . . . . . . . . . . . : <pc>", r.Text);
        foreach (var kept in new[] { "A4-C3-F0-11-22-33", "fe80::1c2d:3e4f:5a6b:7c8d%12", "2001:db8:85a3::8a2e:370:7334", "192.168.1.23", "255.255.255.0",
                     "192.168.1.1", "8.8.8.8", "00-01-00-01-2C-5E-8A-11-A4-C3-F0-11-22-33", "00-E0-4C-68-00-01", "home.lan", "Realtek PCIe GbE Family Controller" })
            Assert.Contains(kept, r.Text);
        Assert.DoesNotContain("JAMIE", r.Text, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, r.MaskedSecrets);
        Assert.False(r.Truncated);
        Assert.Equal(0, r.OmittedLines);
    }

    [Fact]
    public void Ipconfig_all_round_trips_through_expand()
    {
        var filtered = Text(IpconfigAll);
        Assert.Equal(IpconfigAll.ReplaceLineEndings("\n"), F.Expand(filtered, Jamie));
    }

    [Fact]
    public void Get_NetAdapter_keeps_guid_mac_and_device_path()
    {
        var r = Run(NetAdapterList);
        Assert.Contains("{3F1A2B4C-5D6E-4F70-8192-A3B4C5D6E7F8}", r.Text);
        Assert.Contains("A4-C3-F0-11-22-33", r.Text);
        Assert.Contains("A4C3F0112233", r.Text);
        Assert.Contains(@"PCI\VEN_8086&DEV_A0F0&SUBSYS_00748086&REV_20\3&11583659&0&A3", r.Text);
        Assert.Contains("SystemName                 : <pc>", r.Text);
        Assert.Equal(0, r.MaskedSecrets);
    }

    [Fact]
    public void Pnputil_enum_drivers_passes_unchanged()
    {
        var r = Run(PnputilDrivers);
        Assert.Equal(PnputilDrivers.ReplaceLineEndings("\n"), r.Text);
        Assert.Equal(0, r.MaskedSecrets);
    }

    [Fact]
    public void Netsh_wlan_interfaces_keeps_the_ssid_and_masks_the_bssid()
    {
        var r = Run(WlanInterfaces);
        Assert.Contains("SSID                   : HomeNet-5G", r.Text);
        Assert.Contains("Profile                : HomeNet-5G", r.Text);
        Assert.Contains("AP BSSID               : <bssid>", r.Text);
        Assert.DoesNotContain("9c:53:22:aa:bb:cc", r.Text);
        Assert.Contains("a4:c3:f0:11:22:33", r.Text);
        Assert.Contains("3f1a2b4c-5d6e-4f70-8192-a3b4c5d6e7f8", r.Text);
        Assert.Equal(1, r.MaskedSecrets);
    }

    [Fact]
    public void Netsh_wlan_profile_key_clear_masks_the_key_only()
    {
        var r = Run(WlanProfileKeyClear);
        Assert.Contains("Key Content            : <secret>", r.Text);
        Assert.DoesNotContain("horse", r.Text);
        Assert.Contains("Security key           : Present", r.Text);
        Assert.Contains("SSID name              : \"HomeNet-5G\"", r.Text);
        Assert.Equal(1, r.MaskedSecrets);
    }

    [Theory]
    [InlineData("    Schlüsselinhalt        : geheim-Passwort1", "    Schlüsselinhalt        : <secret>")]
    [InlineData("    Contenu de la clé      : motdepasse99", "    Contenu de la clé      : <secret>")]
    [InlineData("    Contenido de la clave  : clave secreta", "    Contenido de la clave  : <secret>")]
    [InlineData("    Kennwort: hunter2", "    Kennwort: <secret>")]
    [InlineData("    Passwort : hunter2", "    Passwort : <secret>")]
    [InlineData("    Mot de passe : hunter2", "    Mot de passe : <secret>")]
    [InlineData("    Contraseña: hunter2", "    Contraseña: <secret>")]
    [InlineData("Seriennummer : PF2ABCDE", "Seriennummer : <secret>")]
    [InlineData("Numéro de série : PF2ABCDE", "Numéro de série : <secret>")]
    [InlineData("Número de serie: PF2ABCDE", "Número de serie: <secret>")]
    [InlineData(" Volume Serial Number is 5A3C-1B2F", " Volume Serial Number is <secret>")]
    [InlineData("Produktschlüssel: ABCDE-FGHIJ-KLMNO-PQRST-UVWXY", "Produktschlüssel: <secret>")]
    public void Localised_labels_mask_their_value(string line, string expected) => Assert.Equal(expected, Text(line));

    [Fact]
    public void Whoami_upn_becomes_an_email_mask_and_whoami_a_placeholder_pair()
    {
        var upn = Run("jamie.smith@contoso.com");
        Assert.Equal("<email>", upn.Text);
        Assert.Equal(1, upn.MaskedSecrets);
        Assert.Equal(@"<pc>\<user>", Text(@"desktop-jamie7\jamie"));
        Assert.Equal(@"<domain>\<user>", Text(@"contoso\jamie"));
    }

    [Fact]
    public void Win32_BIOS_masks_the_serial_and_keeps_the_rest()
    {
        var r = Run(Bios);
        Assert.Contains("SerialNumber      : <secret>", r.Text);
        Assert.DoesNotContain("PF2ABCDE", r.Text);
        Assert.Contains("SMBIOSBIOSVersion : N2ZET41W (1.24 )", r.Text);
        Assert.Contains("Version           : LENOVO - 1240", r.Text);
        Assert.Equal(1, r.MaskedSecrets);
    }

    [Fact]
    public void A_serial_column_in_a_table_is_masked_down_to_the_blank_line()
    {
        const string table = """
            IdentifyingNumber Name           Vendor Version
            ----------------- ----           ------ -------
            PF2ABCDE          20XW004GUS     LENOVO ThinkPad X1

            Name           Version
            ----           -------
            PF2ABCDE-ish   1.0
            """;
        var text = Text(table);
        Assert.Contains("<secret>          20XW004GUS     LENOVO ThinkPad X1", text);
        Assert.Contains("PF2ABCDE-ish   1.0", text); // after the blank line the column is over
        Assert.Equal(1, text.Split('\n').Count(l => l.Contains("<secret>")));

        var wmic = Text("SerialNumber\nWD-WCC4E1234567\n\n");
        Assert.Equal("SerialNumber\n<secret>", wmic);
    }

    [Fact]
    public void Get_ComputerInfo_masks_ids_and_owner_and_replaces_names()
    {
        var r = Run(ComputerInfo);
        string Line(string label) => r.Text.Split('\n').Single(l => l.StartsWith(label + " ", StringComparison.Ordinal));
        Assert.EndsWith(": <secret>", Line("WindowsProductId"));
        Assert.EndsWith(": <secret>", Line("BiosSeralNumber"));
        Assert.EndsWith(": <secret>", Line("OsSerialNumber"));
        Assert.EndsWith(": <email>", Line("WindowsRegisteredOwner"));
        Assert.EndsWith(": <email>", Line("CsPrimaryOwnerName"));
        Assert.EndsWith(": <pc>", Line("CsName"));
        Assert.EndsWith(": <pc>", Line("CsDNSHostName"));
        Assert.EndsWith(@": <pc>\<user>", Line("CsUserName"));
        Assert.EndsWith(@": \\<pc>", Line("LogonServer"));
        Assert.EndsWith(": WORKGROUP", Line("CsDomain"));
        Assert.EndsWith(@": C:\WINDOWS", Line("WindowsSystemRoot"));
        Assert.EndsWith(": 26100.1.amd64fre.ge_release.240331-1435", Line("WindowsBuildLabEx"));
        Assert.DoesNotContain("PF2ABCDE", r.Text);
        Assert.DoesNotContain("00330", r.Text);
        Assert.Equal(5, r.MaskedSecrets);
    }

    [Fact]
    public void Systeminfo_masks_the_product_id_and_owner()
    {
        const string raw = """
            Host Name:                     DESKTOP-JAMIE7
            OS Name:                       Microsoft Windows 11 Pro
            Registered Owner:              jamie@outlook.com
            Product ID:                    00330-80000-00000-AA123
            System Manufacturer:           LENOVO
            BIOS Version:                  LENOVO N2ZET41W (1.24 ), 12/01/2023
            Domain:                        WORKGROUP
            Logon Server:                  \\DESKTOP-JAMIE7
            Hotfix(s):                     3 Hotfix(s) Installed.
                                           [01]: KB5034441
            """;
        Assert.Equal("""
            Host Name:                     <pc>
            OS Name:                       Microsoft Windows 11 Pro
            Registered Owner:              <email>
            Product ID:                    <secret>
            System Manufacturer:           LENOVO
            BIOS Version:                  LENOVO N2ZET41W (1.24 ), 12/01/2023
            Domain:                        WORKGROUP
            Logon Server:                  \\<pc>
            Hotfix(s):                     3 Hotfix(s) Installed.
                                           [01]: KB5034441
            """.ReplaceLineEndings("\n"), Text(raw));
    }

    // ------------------------------------------------------------------ paths and names

    [Theory]
    [InlineData(@"C:\Users\jamie\Documents\taxes.pdf", @"%USERPROFILE%\Documents\taxes.pdf")]
    [InlineData(@"c:\users\JAMIE\Downloads", @"%USERPROFILE%\Downloads")]
    [InlineData(@"C:\Users\jamie", @"%USERPROFILE%")]
    [InlineData(@"  Directory: C:\Users\jamie\AppData\Local\Temp", @"  Directory: %LOCALAPPDATA%\Temp")]
    [InlineData(@"""C:\Users\jamie\AppData\Roaming\Code\logs""", @"""%APPDATA%\Code\logs""")]
    [InlineData(@"C:\Users\jamie.old\x.txt", @"C:\Users\<user>.old\x.txt")]
    [InlineData(@"C:\Users\jamie2\x.txt", @"C:\Users\<user>2\x.txt")]
    [InlineData(@"C:\Users\JAMIE~1\AppData", @"C:\Users\<user>~1\AppData")]
    [InlineData(@"C:/Users/jamie/x.txt", @"C:/Users/<user>/x.txt")]
    [InlineData(@"\\?\C:\Users\jamie\x", @"\\?\%USERPROFILE%\x")]
    public void Paths_under_the_profile_become_folder_placeholders(string raw, string expected) => Assert.Equal(expected, Text(raw));

    [Theory]
    [InlineData("jamieBackup", "<user>Backup")]
    [InlineData("jamie-pc", "<user>-pc")]
    [InlineData("jamie_old", "<user>_old")]
    [InlineData("MyJamie", "My<user>")]
    [InlineData("jamie2024", "<user>2024")]
    [InlineData("Jamieson", "Jamieson")]
    [InlineData("Benjamie", "Benjamie")]
    [InlineData("JAMIEBACKUP", "JAMIEBACKUP")]
    [InlineData("Backup of DESKTOP-JAMIE7.local", "Backup of <pc>.local")]
    [InlineData("DESKTOP-JAMIE7$", "<pc>$")]
    [InlineData("CONTOSO\\svc-backup", "<domain>\\svc-backup")]
    [InlineData("ContosoCloud", "ContosoCloud")] // domains match as whole words only
    public void Compound_names_follow_the_boundary_rule(string raw, string expected) => Assert.Equal(expected, Text(raw));

    [Fact]
    public void A_short_user_name_is_shown_and_network_lines_survive()
    {
        var map = PlaceholderMap.Create(["Al"], ["AL-PC"], [], @"C:\Users\Al");
        Assert.Equal(@"%USERPROFILE%\Desktop", Text(@"C:\Users\Al\Desktop", map));
        Assert.Equal(@"<pc>\Al", Text(@"AL-PC\Al", map));
        Assert.Equal("Realtek PCIe GbE Family Controller (AL)", Text("Realtek PCIe GbE Family Controller (AL)", map));
        Assert.Equal("   IPv4 Address. . . : 192.168.1.23", Text("   IPv4 Address. . . : 192.168.1.23", map));
        var entry = map.Entries.Single(e => e.Kind == PlaceholderKind.User);
        Assert.False(entry.InOutput);
        Assert.Equal("Get-LocalUser -Name Al", F.Expand("Get-LocalUser -Name <user>", map));
    }

    [Fact]
    public void A_common_user_name_is_not_replaced_but_its_profile_is()
    {
        var map = PlaceholderMap.Create(["Owner"], ["DESKTOP-K2L9QX"], [], @"C:\Users\Owner");
        Assert.Equal("Owner of this file: Owner", Text("Owner of this file: Owner", map));
        Assert.Equal(@"%USERPROFILE%\Pictures", Text(@"C:\Users\Owner\Pictures", map));
        Assert.False(map.Entries.Single(e => e.Kind == PlaceholderKind.User).InOutput);
    }

    [Fact]
    public void Full_width_look_alikes_are_folded_before_matching()
    {
        Assert.Equal("Owner: <user>", Text("Owner: ＪＡＭＩＥ"));
        Assert.Equal("ｆｕｌｌ ｗｉｄｔｈ", Text("ｆｕｌｌ ｗｉｄｔｈ")); // no name inside: left as it was
    }

    [Fact]
    public void A_name_inside_an_email_or_secret_is_masked_with_it()
    {
        Assert.Equal("<email>", Text("jamie@outlook.com"));
        Assert.Equal("Key Content : <secret>", Text("Key Content : jamie1234"));
    }

    // ------------------------------------------------------------------ the map and Expand

    [Fact]
    public void FromIdentity_numbers_extra_names_and_finds_the_domain()
    {
        var id = new ScrubIdentity(["jamie", "jamie_000", "JAMIE"], ["DESKTOP-JAMIE7", "CONTOSO"], [@"C:\Users\jamie_000\"]);
        var map = PlaceholderMap.FromIdentity(id);
        Assert.Equal("jamie", map.ValueOf("<user>"));
        Assert.Equal("jamie_000", map.ValueOf("<user2>"));
        Assert.Null(map.ValueOf("<user3>")); // JAMIE is jamie again
        Assert.Equal("DESKTOP-JAMIE7", map.ValueOf("<pc>"));
        Assert.Equal("CONTOSO", map.ValueOf("<domain>"));
        Assert.Equal(@"C:\Users\jamie_000", map.ValueOf("%USERPROFILE%"));
        Assert.Equal(@"C:\Users\jamie_000\AppData\Local", map.ValueOf("%localappdata%"));
        Assert.Equal(@"C:\Users\jamie_000\AppData\Roaming", map.ValueOf("%APPDATA%"));

        var named = PlaceholderMap.FromIdentity(new ScrubIdentity(["jamie"], ["CONTOSO", "DESKTOP-JAMIE7"], []), domainName: "contoso");
        Assert.Equal("CONTOSO", named.ValueOf("<domain>"));
        Assert.Equal("DESKTOP-JAMIE7", named.ValueOf("<pc>"));
        Assert.Null(named.ValueOf("%USERPROFILE%"));

        Assert.Equal(@"<user2>\file", Text(@"jamie_000\file", map));
    }

    [Fact]
    public void A_local_accounts_domain_is_the_pc()
    {
        var map = PlaceholderMap.Create(["jamie"], ["DESKTOP-JAMIE7"], ["desktop-jamie7"], null);
        Assert.Null(map.ValueOf("<domain>"));
        Assert.Equal(@"<pc>\<user>", Text(@"DESKTOP-JAMIE7\jamie", map));
    }

    [Theory]
    [InlineData(@"Get-ChildItem -LiteralPath 'C:\Users\jamie\Downloads' -Force")]
    [InlineData(@"Get-ChildItem -Path C:\Users\jamie\AppData\Local\Temp | Measure-Object")]
    [InlineData(@"Get-Item C:\Users\jamie\AppData\Roaming\Microsoft\Windows\Recent")]
    [InlineData(@"Get-CimInstance -ClassName Win32_OperatingSystem -ComputerName DESKTOP-JAMIE7")]
    [InlineData(@"Get-LocalUser -Name Jamie")]
    [InlineData(@"Get-Acl C:\Users\jamie\Documents\JamieBackup")]
    [InlineData(@"Resolve-DnsName DESKTOP-JAMIE7.CONTOSO.local")]
    public void Expand_is_the_exact_inverse_on_commands_the_ai_writes_back(string command)
    {
        var shown = Text(command);
        Assert.DoesNotContain("jamie", shown, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("contoso", shown, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(command, F.Expand(shown, Jamie));
    }

    [Fact]
    public void Expand_accepts_any_case_and_leaves_unknown_windows_variables_alone()
    {
        Assert.Equal(@"dir C:\Users\jamie\x", F.Expand(@"dir %userprofile%\x", Jamie));
        Assert.Equal("ping DESKTOP-JAMIE7", F.Expand("ping <PC>", Jamie));
        Assert.Equal(@"dir %SystemRoot%\Temp", F.Expand(@"dir %SystemRoot%\Temp", Jamie));
        Assert.Equal(@"dir %USERPROFILE%\x", F.Expand(@"dir %USERPROFILE%\x", PlaceholderMap.Empty));
        Assert.Equal("Get-Help about_<topic>", F.Expand("Get-Help about_<topic>", Jamie));
    }

    [Theory]
    [InlineData("netsh wlan connect name=<secret>", PlaceholderExpansionException.MaskedValue)]
    [InlineData("Get-LocalUser | Where-Object Name -eq <email>", PlaceholderExpansionException.MaskedValue)]
    [InlineData("Get-ChildItem Registry::HKEY_USERS\\<sid>", PlaceholderExpansionException.MaskedValue)]
    [InlineData("Write-Output <bssid>", PlaceholderExpansionException.MaskedValue)]
    [InlineData("Write-Output <unscrubbable>", PlaceholderExpansionException.MaskedValue)]
    [InlineData("Get-LocalUser -Name <user2>", PlaceholderExpansionException.UnknownPlaceholder)]
    [InlineData("Get-LocalUser -Name <user1>", PlaceholderExpansionException.UnknownPlaceholder)]
    [InlineData("ping <pc3>", PlaceholderExpansionException.UnknownPlaceholder)]
    [InlineData("Get-NetNeighbor -LinkLayerAddress <mac1>", PlaceholderExpansionException.MaskedValue)]
    [InlineData("arp -a | findstr <MAC12>", PlaceholderExpansionException.MaskedValue)]
    [InlineData("Write-Output <mac>", PlaceholderExpansionException.MaskedValue)]
    public void Expand_refuses_masks_and_unknown_placeholders(string command, string code)
    {
        var ex = Assert.Throws<PlaceholderExpansionException>(() => F.Expand(command, Jamie));
        Assert.Equal(code, ex.Code);
        Assert.DoesNotContain("jamie", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Expand_refuses_a_value_that_would_break_quoting()
    {
        var map = PlaceholderMap.Create(["O'Brien"], ["PC-$HOME"], [], @"C:\Users\O'Brien");
        Assert.Equal(PlaceholderExpansionException.UnsafeValue, Assert.Throws<PlaceholderExpansionException>(() => F.Expand(@"dir '%USERPROFILE%\x'", map)).Code);
        Assert.Equal(PlaceholderExpansionException.UnsafeValue, Assert.Throws<PlaceholderExpansionException>(() => F.Expand("ping <pc>", map)).Code);
        var spaced = PlaceholderMap.Create(["Jamie Smith"], [], [], @"C:\Users\Jamie Smith");
        Assert.Equal(@"dir 'C:\Users\Jamie Smith\x'", F.Expand(@"dir '%USERPROFILE%\x'", spaced));
    }

    // ------------------------------------------------------------------ kept on purpose

    [Theory]
    [InlineData("Class GUID: {4d36e972-e325-11ce-bfc1-08002be10318}")]
    [InlineData("Power Scheme GUID: 381b4222-f694-41f0-9685-ff5bb260df2e  (Balanced) *")]
    [InlineData("InstanceId : 4D36E972-E325-11CE-BFC1-08002BE10318")]
    [InlineData("Interface: 192.168.1.23 --- 0xc")]
    [InlineData("  203.0.113.7           ff-ff-ff-ff-ff-ff     static")]
    [InlineData("Reply from 2001:4860:4860::8888: time=12ms")]
    [InlineData("Physical Address. . . : a4:c3:f0:11:22:33")]
    [InlineData("Hash      : 3A7BD3E2360A3D29EEA436FCFB7E44C735D117C42D1C1835420B6B9942DD4F1B")]
    [InlineData("Thumbprint                                Subject")]
    [InlineData("CDD4EEAE6000AC7F40C3802C171E30148030C072  CN=Microsoft Root Certificate Authority 2011")]
    [InlineData("SID: S-1-5-18  S-1-5-32-544  S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464")]
    [InlineData("https://download.windowsupdate.com/c/msdownload/update/software/defu/2024/11/am_delta_patch.exe")]
    [InlineData("Microsoft.WindowsTerminal_1.21.10351.0_x64__8wekyb3d8bbwe")]
    [InlineData("PasswordRequired : True")]
    [InlineData("UserMayChangePassword : False")]
    [InlineData("Microsoft Basic Display Adapter")]
    [InlineData("Basic authentication is off")]
    [InlineData("DHCPv6 Client DUID. . . : 00-01-00-01-2C-5E-8A-11-A4-C3-F0-11-22-33")]
    [InlineData("Driver Version:     05/12/2023 22.200.0.6")]
    [InlineData("SerialPort : COM3")]
    public void Addresses_ids_hashes_and_harmless_labels_are_kept(string line)
    {
        var r = Run(line);
        Assert.Equal(line, r.Text);
        Assert.Equal(0, r.MaskedSecrets);
    }

    [Fact]
    public void A_folder_placeholder_is_never_flagged_by_a_later_detector()
    {
        const string raw = """
            Path : %USERPROFILE%\AppData
            Expand : %LOCALAPPDATA%\Temp;%APPDATA%\npm
            Mine   : C:\Users\jamie\AppData\Local\Temp
            """;
        var r = Run(raw);
        Assert.Equal("""
            Path : %USERPROFILE%\AppData
            Expand : %LOCALAPPDATA%\Temp;%APPDATA%\npm
            Mine   : %LOCALAPPDATA%\Temp
            """.ReplaceLineEndings("\n"), r.Text);
        Assert.Equal(0, r.MaskedSecrets);
        Assert.Equal(r, Run(r.Text)); // filtering filtered text changes nothing
    }

    // ------------------------------------------------------------------ other devices' hardware addresses

    private const string ArpTable = """
        Interface: 192.168.1.23 --- 0xc
          Internet Address      Physical Address      Type
          192.168.1.1           9c-53-22-aa-bb-cc     dynamic
          192.168.1.40          3c-22-fb-12-34-56     dynamic
          192.168.1.41          9c-53-22-aa-bb-cc     dynamic
          192.168.1.255         ff-ff-ff-ff-ff-ff     static
          224.0.0.22            01-00-5e-00-00-16     static
          239.255.255.250       01-00-5e-7f-ff-fa     static
          255.255.255.255       ff-ff-ff-ff-ff-ff     static
        """;

    private const string NetNeighbor = """
        ifIndex IPAddress                     LinkLayerAddress      State       PolicyStore
        ------- ---------                     ----------------      -----       -----------
        12      ff02::1:ff11:2233             33-33-FF-11-22-33     Permanent   ActiveStore
        12      fe80::9e53:22ff:feaa:bbcc     9C-53-22-AA-BB-CC     Stale       ActiveStore
        12      192.168.1.40                  3C:22:FB:12:34:56     Reachable   ActiveStore
        12      192.168.1.77                  00-00-00-00-00-00     Unreachable ActiveStore
        12      192.168.1.23                  A4-C3-F0-11-22-33     Permanent   ActiveStore
        12      192.168.1.90                  DE-AD-0B-EE-F0-01     Stale       ActiveStore
        """;

    [Fact]
    public void Arp_table_numbers_neighbours_and_shows_a_duplicate()
    {
        var r = Run(ArpTable);
        Assert.Equal("""
            Interface: 192.168.1.23 --- 0xc
              Internet Address      Physical Address      Type
              192.168.1.1           <mac1>     dynamic
              192.168.1.40          <mac2>     dynamic
              192.168.1.41          <mac1>     dynamic
              192.168.1.255         ff-ff-ff-ff-ff-ff     static
              224.0.0.22            01-00-5e-00-00-16     static
              239.255.255.250       01-00-5e-7f-ff-fa     static
              255.255.255.255       ff-ff-ff-ff-ff-ff     static
            """.ReplaceLineEndings("\n"), r.Text);
        Assert.Equal(3, r.MaskedSecrets);
    }

    [Fact]
    public void Get_NetNeighbor_keeps_own_group_and_empty_addresses_and_numbers_across_case_and_separator()
    {
        var r = Run(ArpTable + "\n\n" + NetNeighbor);
        var rows = r.Text.Split('\n');
        string Row(string ip) => rows.Single(l => l.StartsWith("12      " + ip + " ", StringComparison.Ordinal));
        Assert.Contains("33-33-FF-11-22-33", Row("ff02::1:ff11:2233"));
        Assert.Contains("<mac1>", Row("fe80::9e53:22ff:feaa:bbcc")); // the router again, upper case
        Assert.Contains("<mac2>", Row("192.168.1.40"));               // the phone again, with colons
        Assert.Contains("00-00-00-00-00-00", Row("192.168.1.77"));
        Assert.Contains("A4-C3-F0-11-22-33", Row("192.168.1.23"));    // this PC
        Assert.Contains("<mac3>", Row("192.168.1.90"));
        Assert.Equal(6, r.MaskedSecrets);
        Assert.DoesNotContain("9c-53", r.Text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("3c-22", r.Text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("3c:22", r.Text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Numbering_starts_again_in_each_output()
    {
        Assert.Equal("gw <mac1>", Text("gw 3c-22-fb-12-34-56"));
        Assert.Equal("gw <mac1>", Text("gw 9c-53-22-aa-bb-cc"));
    }

    [Fact]
    public void Ipconfig_shows_the_pcs_own_addresses_and_masks_them_when_none_are_known()
    {
        var own = Run(IpconfigAll);
        Assert.Contains("Physical Address. . . . . . . . . : A4-C3-F0-11-22-33", own.Text);
        Assert.Contains("Physical Address. . . . . . . . . : 00-E0-4C-68-00-01", own.Text);

        var unknown = Run(IpconfigAll, PlaceholderMap.Create(["Jamie"], ["DESKTOP-JAMIE7"], ["CONTOSO"], @"C:\Users\jamie"));
        Assert.Contains("Physical Address. . . . . . . . . : <mac1>", unknown.Text);
        Assert.Contains("Physical Address. . . . . . . . . : <mac2>", unknown.Text);
        Assert.Contains("00-01-00-01-2C-5E-8A-11-A4-C3-F0-11-22-33", unknown.Text); // a DUID is not an address
        Assert.Equal(2, unknown.MaskedSecrets);
        Assert.Contains("Physical Address. . . . . . . . . : <mac1>", Run(IpconfigAll, Jamie.WithOwnMacs([])).Text);
    }

    [Theory]
    [InlineData("PermanentAddress           : A4C3F0112233", "PermanentAddress           : A4C3F0112233")]
    [InlineData("LinkLayerAddress : 3C22FB123456", "LinkLayerAddress : <mac1>")]
    [InlineData("MACAddress : 3C:22:FB:12:34:56", "MACAddress : <mac1>")]
    [InlineData("Router 3c22.fb12.3456 on Gi0/1", "Router <mac1> on Gi0/1")]
    [InlineData("seen \"3c22fb123456\", then (3C-22-FB-12-34-56).", "seen \"<mac1>\", then (<mac1>).")]
    [InlineData("Bytes received 123456789012", "Bytes received 123456789012")]
    [InlineData("addr 2001:db8:aa:bb:cc:dd:ee:ff", "addr 2001:db8:aa:bb:cc:dd:ee:ff")]
    [InlineData("addr ::aa:bb:cc:dd:ee:ff", "addr ::aa:bb:cc:dd:ee:ff")]
    [InlineData("mixed 3c-22:fb-12:34-56", "mixed 3c-22:fb-12:34-56")]
    public void Hardware_address_forms(string raw, string expected) => Assert.Equal(expected, Text(raw));

    /// <summary>S-19: a USB device's serial inside its instance ID is masked; Windows' own port-based IDs and the rest stay.</summary>
    [Theory]
    [InlineData(@"USBSTOR\Disk&Ven_Fabrikam&Prod_Stick&Rev_1.00\4C530001234567890123&0", @"USBSTOR\Disk&Ven_Fabrikam&Prod_Stick&Rev_1.00\<secret>&0")]
    [InlineData(@"InstanceId : USB\VID_0781&PID_5583\4C530001234567", @"InstanceId : USB\VID_0781&PID_5583\<secret>")]
    [InlineData(@"\\?\usbstor#disk&ven_fabrikam&prod_stick&rev_1.00#4c530001234567&0#{53f56307-b6bf-11d0-94f2-00a0c91efb8b}", @"\\?\usbstor#disk&ven_fabrikam&prod_stick&rev_1.00#<secret>&0#{53f56307-b6bf-11d0-94f2-00a0c91efb8b}")]
    [InlineData(@"USB\VID_046D&PID_C52B\5&2A3B4C5D&0&3", @"USB\VID_046D&PID_C52B\5&2A3B4C5D&0&3")]
    [InlineData(@"USB\ROOT_HUB30\4&1A2B3C4D&0&0", @"USB\ROOT_HUB30\4&1A2B3C4D&0&0")]
    [InlineData(@"USB\VID_046D&PID_C52B&MI_00\ABCDEFGH", @"USB\VID_046D&PID_C52B&MI_00\ABCDEFGH")]
    [InlineData(@"PCI\VEN_8086&DEV_A0F0&SUBSYS_00748086&REV_20\3&11583659&0&A3", @"PCI\VEN_8086&DEV_A0F0&SUBSYS_00748086&REV_20\3&11583659&0&A3")]
    public void Usb_serials_in_instance_ids(string raw, string expected) => Assert.Equal(expected, Text(raw));

    /// <summary>S-37: a Bluetooth device's address in its instance ID is masked too (it was kept before; the service GUIDs still are).</summary>
    [Theory]
    [InlineData(@"BTHENUM\{0000110b-0000-1000-8000-00805f9b34fb}_VID&0001004c\7&1a2b3c4d&0&3C22FB123456_C00000000", @"BTHENUM\{0000110b-0000-1000-8000-00805f9b34fb}_VID&0001004c\7&1a2b3c4d&0&<secret>_C00000000")]
    [InlineData(@"InstanceId : BTHENUM\Dev_3C22FB123456\7&2B3C4D5E&0&BluetoothDevice_3C22FB123456", @"InstanceId : BTHENUM\Dev_<secret>\7&2B3C4D5E&0&BluetoothDevice_<secret>")]
    [InlineData(@"BTHLE\Dev_3c22fb123456\8&1f2e3d4c&0&3c22fb123456", @"BTHLE\Dev_<secret>\8&1f2e3d4c&0&<secret>")]
    [InlineData(@"BTHLEDevice\{00001800-0000-1000-8000-00805f9b34fb}_Dev_VID&02045e_PID&0b13_REV&0509_3c22fb123456\9&1a2b3c&0&0001", @"BTHLEDevice\{00001800-0000-1000-8000-00805f9b34fb}_Dev_VID&02045e_PID&0b13_REV&0509_<secret>\9&1a2b3c&0&0001")]
    [InlineData(@"\\?\bthenum#{0000110b-0000-1000-8000-00805f9b34fb}_vid&0001004c#7&1a2b3c4d&0&3c22fb123456_c00000000#{x}", @"\\?\bthenum#{0000110b-0000-1000-8000-00805f9b34fb}_vid&0001004c#7&1a2b3c4d&0&<secret>_c00000000#{x}")]
    [InlineData(@"BTH\MS_BTHPAN\7&1A2B3C4D&0&2", @"BTH\MS_BTHPAN\7&1A2B3C4D&0&2")]
    public void Bluetooth_addresses_in_instance_ids(string raw, string expected) => Assert.Equal(expected, Text(raw));

    [Fact]
    public void Own_addresses_are_normalised()
    {
        var map = Jamie.WithOwnMacs(["a4:c3:f0:11:22:33", "not a mac", null, "00-E0-4C-68-00-01-02"]);
        Assert.Equal(new[] { "A4C3F0112233" }, map.OwnMacs);
        Assert.Equal("A4C3F0112233", PlaceholderMap.NormalizeMac("a4c3.f011.2233"));
        Assert.Null(PlaceholderMap.NormalizeMac("a4c3f011223"));
        Assert.Equal("<pc>", Text("DESKTOP-JAMIE7", map)); // the names come along
        Assert.Equal(PlaceholderMap.Create(["x"], [], [], null, ["A4C3F0112233"]).OwnMacs, PlaceholderMap.FromIdentity(new ScrubIdentity(["x"], [], []), ownMacs: ["a4-c3-f0-11-22-33"]).OwnMacs);
    }

    // ------------------------------------------------------------------ secrets

    [Theory]
    [InlineData("Authorization: Bearer eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxMjM0NTY3ODkwIn0.abc", "Authorization: <secret>")]
    [InlineData("curl -H 'X: Bearer abcDEF123456789xyz' x", "curl -H 'X: Bearer <secret>' x")]
    [InlineData("Proxy: Basic dXNlcjpwYXNzd29yZA==", "Proxy: Basic <secret>")]
    [InlineData("aws_access_key_id = AKIAIOSFODNN7EXAMPLE", "aws_access_key_id = <secret>")]
    [InlineData("key AKIAIOSFODNN7EXAMPLE used", "key <secret> used")]
    [InlineData("token ghp_abcdefghijklmnopqrstuvwxyz0123456789 here", "token <secret> here")]
    [InlineData("OPENAI sk-proj-abcdefghijklmnop1234 set", "OPENAI <secret> set")]
    [InlineData("jwt eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxMjM0NTY3ODkwIn0.sig end", "jwt <secret> end")]
    [InlineData("Server=db;User Id=sa;Password=Pa55word!;", "Server=db;User Id=sa;Password=<secret>;")]
    [InlineData("https://acct.blob.core.windows.net/c?sv=2022-11-02&sig=AbCdEf%2Bgh123&se=x", "https://acct.blob.core.windows.net/c?sv=2022-11-02&sig=<secret>&se=x")]
    [InlineData("proxy http://bob:hunter2@proxy.lan:8080", "proxy http://bob:<secret>@proxy.lan:8080")]
    [InlineData("Product key: VK7JG-NPHTM-C97JM-9MPGT-3V66T", "Product key: <secret>")]
    [InlineData("installed with VK7JG-NPHTM-C97JM-9MPGT-3V66T today", "installed with <secret> today")]
    [InlineData("OA3xOriginalProductKey : ABCDE-12345-FGHIJ-67890-KLMNO", "OA3xOriginalProductKey : <secret>")]
    [InlineData("RecoveryPassword : 123456-234567-345678-456789-567890-678901-789012-890123", "RecoveryPassword : <secret>")]
    [InlineData("    Numerical Password: 123456-234567-345678-456789-567890-678901-789012-890123", "    Numerical Password: <secret>")]
    [InlineData("DigitalProductId : {164, 0, 0, 0...}", "DigitalProductId : <secret>")]
    [InlineData("client_secret=abc123XYZ&x=1", "client_secret=<secret>&x=1")]
    [InlineData("blob AbCdEfGhIjKlMnOp1234QrStUvWxYz5678+/AbCd== end", "blob <secret> end")]
    [InlineData("Owner: S-1-5-21-3623811015-3361044348-30300820-1013", "Owner: <sid>")]
    [InlineData("AzureAD\\S-1-12-1-1234567890-1234567890-1234567890-1234567890", "AzureAD\\<sid>")]
    [InlineData("UUID              : 4C4C4544-0042-3510-8051-B4C04F4B4A32", "UUID              : <secret>")]
    public void Secrets_are_masked_and_the_line_kept(string raw, string expected)
    {
        var r = Run(raw);
        Assert.Equal(expected, r.Text);
        Assert.True(r.MaskedSecrets >= 1);
    }

    [Fact]
    public void A_pem_block_becomes_one_secret_line()
    {
        const string raw = """
            before
            -----BEGIN RSA PRIVATE KEY-----
            MIIEowIBAAKCAQEAxkjj1nXkS4bZzAnotherLineOfBase64Data0123456789
            AnotherLineOfBase64DataThatIsLongEnoughToLookLikeAKey987654321
            -----END RSA PRIVATE KEY-----
            after
            """;
        var r = Run(raw);
        Assert.Equal("before\n-----BEGIN RSA PRIVATE KEY-----\n<secret>\n-----END RSA PRIVATE KEY-----\nafter", r.Text);
        Assert.Equal(1, r.MaskedSecrets);

        var cut = Run("-----BEGIN CERTIFICATE-----\nMIIB\nMIIC");
        Assert.Equal("-----BEGIN CERTIFICATE-----\n<secret>", cut.Text);
        Assert.Equal("x -----BEGIN CERTIFICATE-----<secret>-----END CERTIFICATE----- y", Text("x -----BEGIN CERTIFICATE-----MIIBabc-----END CERTIFICATE----- y"));
    }

    // ------------------------------------------------------------------ cleaning, lines, caps

    [Fact]
    public void Control_characters_escapes_and_bidi_marks_are_removed_but_tabs_kept()
    {
        Assert.Equal("red\tgreen", Text("\u001b[31mred\u001b[0m\tgreen"));
        Assert.Equal("abc", Text("a\0b\u0007c"));
        Assert.Equal("evil.exe", Text("evil\u202e.exe"));
        Assert.Equal("100%", Text("10%\r50%\r100%\r\n"));
        Assert.Equal("a\n\nb", Text("\n\n  \na   \n\n\n\nb\n\n"));
        Assert.Equal("x\ufffdy", Text("x\ud800y"));
        Assert.Equal("", Text(""));
    }

    [Fact]
    public void A_long_line_is_split_without_cutting_a_placeholder()
    {
        var caps = new OutputCaps(16_384, 400, 100);
        var raw = new string('a', 95) + @" C:\Users\jamie\x " + new string('b', 150);
        var r = F.Filter(raw, Jamie, caps);
        var lines = r.Text.Split('\n');
        Assert.All(lines, l => Assert.True(l.Length <= 100, l));
        Assert.Equal(new string('a', 95) + " ", lines[0]);
        Assert.StartsWith(CommandOutputFilter.ContinuedLinePrefix + @"%USERPROFILE%\x ", lines[1]);
        Assert.Equal(raw.Replace(@"C:\Users\jamie", "%USERPROFILE%"), string.Concat(lines.Select((l, i) => i == 0 ? l : l[CommandOutputFilter.ContinuedLinePrefix.Length..])));
        Assert.False(r.Truncated);
    }

    [Fact]
    public void Over_the_line_cap_the_head_and_the_tail_are_kept()
    {
        var raw = string.Join('\n', Enumerable.Range(1, 1000).Select(i => $"line {i}"));
        var r = F.Filter(raw, Jamie, Caps);
        var lines = r.Text.Split('\n');
        Assert.True(r.Truncated);
        Assert.Equal(400, lines.Length);
        Assert.Equal("line 1", lines[0]);
        Assert.Equal("line 1000", lines[^1]);
        Assert.Equal(601, r.OmittedLines);
        Assert.Equal(string.Format(System.Globalization.CultureInfo.InvariantCulture, CommandOutputFilter.OmittedLinesMarker, 601), lines[200]);
        Assert.Equal("line 200", lines[199]);
        Assert.Equal("line 802", lines[201]);
    }

    [Fact]
    public void Over_the_character_cap_the_head_and_the_tail_are_kept()
    {
        var raw = string.Join('\n', Enumerable.Range(1, 100).Select(i => $"{i:D3} " + new string('x', 896)));
        var r = F.Filter(raw, Jamie, Caps);
        Assert.True(r.Text.Length <= Caps.MaxChars, r.Text.Length.ToString(System.Globalization.CultureInfo.InvariantCulture));
        var lines = r.Text.Split('\n');
        Assert.StartsWith("001 ", lines[0]);
        Assert.StartsWith("100 ", lines[^1]);
        Assert.Matches(new Regex("^… \\d+ lines left out …$"), lines.Single(l => l.StartsWith('…')));
        Assert.Equal(100 - (lines.Length - 1), r.OmittedLines);
        Assert.InRange(lines.Count(l => l.StartsWith('0') && l.Length == 900 && int.Parse(l[..3], System.Globalization.CultureInfo.InvariantCulture) <= 10), 8, 10);
    }

    [Fact]
    public void Small_caps_are_refused_and_the_default_is_stated()
    {
        Assert.Equal(new OutputCaps(16_384, 400, 1_000), OutputCaps.Default);
        Assert.Throws<ArgumentOutOfRangeException>(() => F.Filter("x", Jamie, new OutputCaps(16_384, 2, 1_000)));
        Assert.Throws<ArgumentOutOfRangeException>(() => F.Filter("x", Jamie, new OutputCaps(16_384, 400, 10)));
        Assert.Throws<ArgumentOutOfRangeException>(() => F.Filter("x", Jamie, new OutputCaps(500, 400, 1_000)));
    }

    // ------------------------------------------------------------------ fail closed, deterministic

    [Fact]
    public void A_regex_timeout_fails_closed_for_that_line_only()
    {
        var filter = new CommandOutputFilter(line =>
        {
            if (line.Contains("BOOM", StringComparison.Ordinal)) throw new RegexMatchTimeoutException(line, "x", TimeSpan.FromMilliseconds(100));
        });
        var r = filter.Filter("Host: DESKTOP-JAMIE7\nBOOM password hunter2 jamie\nlast line", Jamie, Caps);
        Assert.Equal("Host: <pc>\n<unscrubbable>\nlast line", r.Text);
        Assert.Equal(1, r.MaskedSecrets);
        Assert.DoesNotContain("hunter2", r.Text);
    }

    [Fact]
    public void A_regex_timeout_inside_a_table_keeps_the_serial_column_masked()
    {
        var filter = new CommandOutputFilter(line =>
        {
            if (line.Contains("BOOM", StringComparison.Ordinal)) throw new RegexMatchTimeoutException(line, "x", TimeSpan.FromMilliseconds(100));
        });
        var r = filter.Filter("SerialNumber\nBOOM\nPF2ABCDE", Jamie, Caps);
        Assert.Equal("SerialNumber\n<unscrubbable>\n<secret>", r.Text);
        Assert.Equal(2, r.MaskedSecrets);
    }

    [Fact]
    public void Expand_writes_the_value_as_the_map_holds_it()
    {
        // Windows names and paths ignore case, so "jamieBackup" comes back as "JamieBackup".
        Assert.Equal(@"Get-Acl C:\Users\jamie\JamieBackup", F.Expand(Text(@"Get-Acl C:\Users\jamie\jamieBackup"), Jamie));
    }

    [Fact]
    public void Filter_is_deterministic()
    {
        var all = string.Join("\n\n", IpconfigAll, NetAdapterList, PnputilDrivers, WlanInterfaces, WlanProfileKeyClear, Bios, ComputerInfo);
        var a = Run(all);
        var b = new CommandOutputFilter().Filter(all, PlaceholderMap.Create(["Jamie"], ["DESKTOP-JAMIE7"], ["CONTOSO"], @"C:\Users\jamie", OwnMacs), Caps);
        Assert.Equal(a, b);
        Assert.False(a.Truncated);
    }

    [Fact]
    public void Every_placeholder_the_filter_produces_expands()
    {
        var all = string.Join("\n", IpconfigAll, NetAdapterList, ComputerInfo, @"C:\Users\jamie\AppData\Local\x", @"C:\Users\jamie\AppData\Roaming\y", @"contoso\jamie");
        var text = Text(all);
        foreach (Match m in Regex.Matches(text, @"%[A-Z]+%|<(?:user|pc|domain)\d*>"))
            Assert.NotNull(Jamie.ValueOf(m.Value));
        Assert.Throws<PlaceholderExpansionException>(() => F.Expand(text, Jamie)); // the masks in it cannot go back
    }
}
