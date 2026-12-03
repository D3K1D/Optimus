using OptimizationTool.Engine.Actions.Scripts;
using OptimizationTool.Engine.Commands;

namespace OptimizationTool.Tests.Commands;

/// <summary>
/// The §21 end-review fixes A3 (JSON and CSV forms of secret labels) and A5 (more names in the map), on hand-written
/// output in the shape Windows prints it. Every value is a made-up sample; nothing runs a command or reads the registry.
/// </summary>
public class ReviewAOutputFilterTests
{
    private static readonly CommandOutputFilter F = CommandOutputFilter.Instance;
    private static readonly PlaceholderMap Sam = PlaceholderMap.Create(["sam"], ["DESKTOP-SAMPLE1"], [], @"C:\Users\sam", ["A4-C3-F0-11-22-33"]);

    private static string Text(string raw, PlaceholderMap? map = null) => F.Filter(raw, map ?? Sam, OutputCaps.Default).Text;

    [Fact]
    public void A3_ConvertTo_Json_of_Win32_BIOS_masks_the_serial()
    {
        const string raw = """
            {
                "SMBIOSBIOSVersion":  "1.2.3",
                "Manufacturer":  "Contoso Ltd.",
                "Name":  "Sample BIOS",
                "SerialNumber":  "SN0EXAMPLE7",
                "Version":  "CONTOSO - 1",
                "PSComputerName":  null
            }
            """;
        var text = Text(raw);
        Assert.DoesNotContain("SN0EXAMPLE7", text);
        Assert.Contains("\"SerialNumber\":  <secret>", text);
        Assert.Contains("\"Manufacturer\":  \"Contoso Ltd.\",", text);
    }

    [Fact]
    public void A3_compressed_json_and_other_labels_are_masked()
    {
        var text = Text("{\"Name\":\"Disk 0\",\"SerialNumber\":\"WD-EXAMPLE123\"}");
        Assert.DoesNotContain("WD-EXAMPLE123", text);
        text = Text("    \"ProductKey\":  \"ABCDE12345\",\n    \"password\": \"hunter2sample\",\n    \"BSSID\": \"aa:bb:cc:dd:ee:01\"");
        Assert.DoesNotContain("ABCDE12345", text);
        Assert.DoesNotContain("hunter2sample", text);
        Assert.DoesNotContain("aa:bb:cc:dd:ee:01", text);
    }

    [Fact]
    public void A3_json_state_values_stay()
    {
        var text = Text("    \"PasswordRequired\":  false,\n    \"PasswordExpires\":  null,");
        Assert.Contains("\"PasswordRequired\":  false,", text);
    }

    [Fact]
    public void A3_ConvertTo_Csv_masks_the_serial_column()
    {
        const string raw = """
            #TYPE Selected.Microsoft.Management.Infrastructure.CimInstance
            "FriendlyName","SerialNumber","Size"
            "Sample NVMe 1TB","0025_38B1_0000_TEST.","1000204886016"
            "Sample HDD","WD-EXAMPLE123","2000398934016"
            """;
        var text = Text(raw);
        Assert.DoesNotContain("0025_38B1_0000_TEST.", text);
        Assert.DoesNotContain("WD-EXAMPLE123", text);
        Assert.Contains("\"Sample NVMe 1TB\",\"<secret>\",\"1000204886016\"", text);
        Assert.Contains("\"FriendlyName\",\"SerialNumber\",\"Size\"", text);
    }

    [Fact]
    public void A3_csv_with_another_delimiter_a_single_column_and_a_value_over_lines()
    {
        var text = Text("\"Name\";\"IdentifyingNumber\"\n\"Sample PC\";\"PF0EXAMPLE\"");
        Assert.DoesNotContain("PF0EXAMPLE", text);
        Assert.Contains("\"Sample PC\";\"<secret>\"", text);

        text = Text("\"SerialNumber\"\n\"SN0EXAMPLE7\"\n\"SN0EXAMPLE8\"");
        Assert.DoesNotContain("SN0EXAMPLE", text);

        // A quoted value that runs over two lines doesn't parse: its lines are masked whole.
        text = Text("\"Name\",\"SerialNumber\"\n\"Disk\",\"SN0EX\nAMPLE7\"");
        Assert.DoesNotContain("SN0EX", text);
        Assert.DoesNotContain("AMPLE7", text);
    }

    [Fact]
    public void Final_S_item_8_every_delimiter_the_classifier_allows_is_read_by_the_filter()
    {
        // The classifier allows comma, semicolon, tab and bar (ReviewAClassifierTests); each masks the serial column.
        foreach (var d in new[] { ',', ';', '\t', '|' })
        {
            var text = Text($"\"FriendlyName\"{d}\"SerialNumber\"\n\"Sample HDD\"{d}\"WD-EXAMPLE123\"");
            Assert.DoesNotContain("WD-EXAMPLE123", text);
            Assert.Contains($"\"Sample HDD\"{d}\"<secret>\"", text);
        }
        // A space is one the filter can't read (a header can't be told from text): the classifier refuses it.
        Assert.Contains("WD-EXAMPLE123", Text("\"FriendlyName\" \"SerialNumber\"\n\"Sample HDD\" \"WD-EXAMPLE123\""));
    }

    [Fact]
    public void A3_a_blank_line_ends_the_csv_columns()
    {
        var text = Text("\"Name\",\"SerialNumber\"\n\"Disk\",\"SN0EXAMPLE7\"\n\n\"Plain\",\"Row\"");
        Assert.Contains("\"Plain\",\"Row\"", text);
    }

    // ------------------------------------------------------------------ A5

    private static PlaceholderMap Map() => PlaceholderMap.FromIdentity(
        new ScrubIdentity(["sam"], ["DESKTOP-SAMPLE1"], [@"C:\Users\sam"]).WithNames(
            fullNames: ["Sam Q. Example"], owners: ["sam.example@outlook.example", "Example Family Org", "Dell Inc."],
            emails: ["sam.example@outlook.example"], dnsDomains: ["corp.example.org"]));

    [Fact]
    public void A5_Get_LocalUser_full_name_is_replaced()
    {
        const string raw = """
            Name FullName
            ---- --------
            sam  Sam Q. Example
            """;
        var text = Text(raw, Map());
        Assert.DoesNotContain("Example", text);
        Assert.DoesNotContain("Sam Q.", text);
    }

    [Fact]
    public void A5_whoami_fqdn_and_ipconfig_all_hide_the_dns_domain()
    {
        var text = Text("CN=Sam Q. Example,OU=Staff,DC=corp,DC=example,DC=org", Map());
        Assert.DoesNotContain("Example", text, StringComparison.OrdinalIgnoreCase);
        text = Text("""
               Host Name . . . . . . . . . . . . : DESKTOP-SAMPLE1
               Primary Dns Suffix  . . . . . . . : corp.example.org
               DNS Suffix Search List. . . . . . : corp.example.org
            """, Map());
        Assert.DoesNotContain("corp.example.org", text);
        Assert.DoesNotContain("DESKTOP-SAMPLE1", text);
        Assert.Contains("<domain>", text);
    }

    [Fact]
    public void A5_owner_organisation_and_email_are_names_but_a_makers_name_stays()
    {
        var map = Map();
        var text = Text("RegisteredOwner : sam.example@outlook.example\nRegisteredOrganization : Example Family Org\nManufacturer : Dell Inc.", map);
        Assert.DoesNotContain("outlook.example", text);
        Assert.DoesNotContain("Example Family Org", text);
        Assert.Contains("Dell Inc.", text);
        Assert.DoesNotContain(map.Entries, e => e.Value == "Dell Inc.");
        // The e-mail's local part alone is a name too.
        Assert.DoesNotContain("sam.example", Text(@"C:\Users\Public\sam.example\notes", map));
    }

    [Fact]
    public void A5_common_dns_labels_are_not_names()
    {
        var id = new ScrubIdentity(["sam"], ["DESKTOP-SAMPLE1"], []).WithNames(dnsDomains: ["home.lan", "local"]);
        Assert.Equal(["home.lan", "local"], id.DomainNames);
    }
}
