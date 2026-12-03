using System.Text.Json.Nodes;
using OptimizationTool.Engine.Commands;
using OptimizationTool.Windows.Commands;

namespace OptimizationTool.Windows.Tests.Commands;

/// <summary>The bootstrap check: what matches the manifest on this PC is offered, anything else is not.</summary>
public sealed class WorkerCatalogTests
{
    private static readonly CommandManifest Manifest = CommandManifest.Default;

    private static WorkerCatalog? Compute(FakeCommandWorld world, Func<string, bool>? plain = null)
    {
        var frame = new JsonObject { ["commands"] = new JsonArray([.. world.Describe()]) };
        var local = WorkerCatalog.ReadDescribe(frame);
        Assert.NotNull(local);
        return WorkerCatalog.Compute(Manifest, local, FakeCommandWorld.System32, plain ?? (_ => true));
    }

    [Fact]
    public void A_matching_pc_offers_every_manifest_command_and_native_tool()
    {
        var catalog = Compute(new FakeCommandWorld());
        Assert.NotNull(catalog);
        foreach (var name in Manifest.Cmdlets.Keys) Assert.Contains(name, catalog.Offered);
        foreach (var (name, n) in Manifest.Natives.Where(kv => kv.Value.Present)) Assert.Contains(name, catalog.Offered);
        Assert.Equal(FakeCommandWorld.Modules + @"\Microsoft.PowerShell.Utility\Microsoft.PowerShell.Utility.psd1", catalog.ModulePaths[WorkerCatalog.UtilityModule]);
        Assert.False(catalog.ModulePaths.ContainsKey(WorkerCatalog.CoreModule));
        Assert.Equal(WorkerCatalog.CoreModule, catalog.CmdletModules["Where-Object"]);
    }

    [Fact]
    public void A_parameter_name_that_differs_is_not_offered()
    {
        var world = new FakeCommandWorld
        {
            MutateDescribe = list =>
            {
                ((JsonArray)list.Single(c => (string?)c["name"] == "Get-Service")["parameters"]!).Add("BrandNew");
                var date = (JsonArray)list.Single(c => (string?)c["name"] == "Get-Date")["parameters"]!;
                date.Remove(date.Single(p => (string?)p == "Format"));
            },
        };
        var catalog = Compute(world)!;
        Assert.DoesNotContain("Get-Service", catalog.Offered);
        Assert.DoesNotContain("Get-Date", catalog.Offered);
        Assert.Contains("Get-Process", catalog.Offered);
    }

    [Fact]
    public void A_different_module_or_a_module_outside_system32_is_not_offered()
    {
        var world = new FakeCommandWorld
        {
            MutateDescribe = list =>
            {
                list.Single(c => (string?)c["name"] == "Get-NetAdapter")["module"] = "EvilNetAdapter";
                var tpm = list.Single(c => (string?)c["name"] == "Get-Tpm");
                tpm["base"] = @"C:\Users\x\Documents\WindowsPowerShell\Modules\TrustedPlatformModule";
                tpm["path"] = @"C:\Users\x\Documents\WindowsPowerShell\Modules\TrustedPlatformModule\TrustedPlatformModule.psd1";
                var smb = list.Single(c => (string?)c["name"] == "Get-SmbShare");
                smb["path"] = FakeCommandWorld.Modules + @"\..\..\..\..\Temp\SmbShare.psd1";
                list.RemoveAll(c => (string?)c["name"] == "Get-HotFix");
                list.Single(c => (string?)c["name"] == "Get-Volume")["type"] = "Alias";
            },
        };
        var catalog = Compute(world)!;
        Assert.DoesNotContain("Get-NetAdapter", catalog.Offered);
        Assert.DoesNotContain("Get-Tpm", catalog.Offered);
        Assert.DoesNotContain("Get-SmbShare", catalog.Offered);
        Assert.DoesNotContain("Get-HotFix", catalog.Offered);
        Assert.DoesNotContain("Get-Volume", catalog.Offered);
        Assert.Contains("Get-NetIPAddress", catalog.Offered);
    }

    [Fact]
    public void A_native_tool_missing_or_behind_a_link_in_system32_is_not_offered()
    {
        var catalog = Compute(new FakeCommandWorld(), p => !p.EndsWith(@"\ipconfig.exe", StringComparison.OrdinalIgnoreCase))!;
        Assert.DoesNotContain("ipconfig.exe", catalog.Offered);
        Assert.Contains("netsh.exe", catalog.Offered);
    }

    [Fact]
    public void Without_the_formatter_nothing_can_run_and_the_catalog_is_unavailable()
    {
        var world = new FakeCommandWorld { MutateDescribe = list => list.RemoveAll(c => (string?)c["name"] == "Out-String") };
        Assert.Null(Compute(world));
    }

    [Fact]
    public void A_malformed_describe_answer_is_unreadable()
    {
        Assert.Null(WorkerCatalog.ReadDescribe(new JsonObject { ["commands"] = "x" }));
        Assert.Null(WorkerCatalog.ReadDescribe(new JsonObject { ["commands"] = new JsonArray(new JsonObject { ["name"] = "Get-Date" }) }));
        Assert.Null(WorkerCatalog.ReadDescribe(new JsonObject
        {
            ["commands"] = new JsonArray(new JsonObject { ["name"] = "Get-Date", ["module"] = "m", ["parameters"] = new JsonArray(1) }),
        }));
    }

    [Fact]
    public async Task The_factory_offers_what_matched_and_a_run_of_a_command_not_offered_never_reaches_the_worker()
    {
        var world = new FakeCommandWorld
        {
            MutateDescribe = list => list.Single(c => (string?)c["name"] == "Get-Service")["module"] = "Other",
        };
        var worker = world.Start();
        Assert.DoesNotContain("Get-Service", worker.Offered);
        Assert.Contains("Get-Date", worker.Offered);
        var spec = new CommandSpec(1, [new SpecStatement([new SpecElement(SpecKinds.Cmdlet, "Get-Service", "Microsoft.PowerShell.Management", [])], false)]);
        var r = await worker.RunAsync(spec, new CommandRunLimits(TimeSpan.FromSeconds(5), 1000), null, CancellationToken.None);
        Assert.Equal(CommandRunState.NotStarted, r.State);
        Assert.Equal(CommandRunCodes.NotOffered, r.Code);
        Assert.Empty(world.RunRequests());
    }

    [Fact]
    public void The_check_runs_once_per_factory()
    {
        var world = new FakeCommandWorld();
        var factory = world.Factory();
        Assert.NotNull(factory.Start("a"));
        Assert.NotNull(factory.Start("b"));
        Assert.Single(world.Workers.SelectMany(w => w.Requests), r => (string?)r["op"] == "describe");
    }

    [Fact]
    public void Modules_load_after_utility_management_and_their_own_dependencies()
    {
        Assert.Equal(new[] { WorkerCatalog.UtilityModule, WorkerCatalog.ManagementModule }, WorkerCatalog.Closure([WorkerCatalog.CoreModule]));
        Assert.Equal(new[] { WorkerCatalog.UtilityModule, WorkerCatalog.ManagementModule, "Appx" }, WorkerCatalog.Closure(["Appx", WorkerCatalog.UtilityModule]));
        Assert.Equal(
            new[] { WorkerCatalog.UtilityModule, WorkerCatalog.ManagementModule, "CimCmdlets", "DnsClient", "NetAdapter", "NetConnection", "NetSecurity", "NetTCPIP" },
            WorkerCatalog.Closure(["NetTCPIP"]));
        var bitLocker = WorkerCatalog.Closure(["BitLocker", "Storage"]);
        Assert.True(bitLocker.ToList().IndexOf("Storage") < bitLocker.ToList().IndexOf("BitLocker"));
        Assert.True(bitLocker.ToList().IndexOf("CimCmdlets") < bitLocker.ToList().IndexOf("Storage"));
        Assert.Equal(bitLocker.Count, bitLocker.Distinct().Count());
    }
}