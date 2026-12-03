using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using OptimizationTool.Engine.Actions;
using OptimizationTool.Windows.Actions.Cleanup;
using OptimizationTool.Transport.Logging;
using OptimizationTool.Windows.Actions.Protection;

namespace OptimizationTool.Windows.Actions.Files;

/// <summary>
/// files.recycle (contracts/m9-ai-powers.md §20.7, §20.11, §20.12): moves 1–20 files or folders the read-only check
/// "Biggest folders and files" found (an item of <see cref="EvidenceCollector"/>, subject <see cref="ItemSubject"/>…, each named by
/// its targetRef; the local <c>value.path</c> and, where Windows records it, <c>value.lastAccess</c>) to the current
/// user's Recycle Bin, and puts them back (undo). User scope; a plan or a fix step.
/// <list type="bullet">
/// <item>Only strictly inside the six known folders and the temporary folder (<see cref="ProtectedTargets.FilePlace"/>).</item>
/// <item>Never a permanent delete. The guarantee is the five pre-checks, run right before each item's write: a fixed local
/// drive, NTFS or ReFS, the bin not off for the drive or by policy, and the item fitting what the bin still holds on that
/// drive (<see cref="BinCapacityBytes"/>); otherwise the item is left out (<see cref="NoBin"/>). Microsoft does not document
/// that Windows tells the progress sink about a too-big item, so the sink (<see cref="RecycleSink"/>) and
/// FOF_WANTNUKEWARNING are only the second line. An item deleted for good anyway is reported as that and ends the run.</item>
/// <item>Cloud folders and placeholders, links (the item, its folders up to the known folder, anything inside a folder), system
/// files, hard-linked files, an own path of 248 characters or more and anything that changed are left out (reasons
/// <see cref="Cloud"/>, <see cref="Unsafe"/>); every item refused → the plan is ineligible with the most common reason.</item>
/// <item>Each item is pinned by path, file identity, size and last change; one operation per item, in order, the pin checked
/// again right before each; no rollback across items. Some moved and some not → partial.</item>
/// <item>Put back moves the recorded bin item back after two cross-checks (its $I record and the shell's DeletedFrom and
/// DateDeleted); a name that is taken, a bin item that is gone or a folder that can't be recreated is refused, never replaced
/// or renamed.</item>
/// </list>
/// </summary>
internal sealed class RecycleFilesHandler(IRecycleFileSystem fs, IRecycleShell shell, Func<DateTimeOffset>? clock = null) : IActionHandler, IItemListHandler
{
    public const string Id = "files.recycle";
    /// <summary>The storage.folders check's evidence as it is stored (<see cref="Engine.Storage.UserFoldersCollector"/>): its items only.</summary>
    public const string EvidenceCollector = Engine.Storage.UserFoldersCollector.CollectorId, ItemSubject = "folders.item.";
    public const int MaxItems = 20, MaxOwnPath = 248, ScanCap = 100_000;
    /// <summary>The most the shell's DateDeleted may differ from the $I record's time (it is that time cut to whole seconds).</summary>
    public static readonly TimeSpan ShellTimeTolerance = TimeSpan.FromSeconds(2);

    /// <summary>Left-out reasons (the design's RecycleApproval leftOut), and the put-back refusals (item states, design v92).</summary>
    public const string Protected = "protected", Cloud = "cloud", NoBin = "noRecycleBin", Unsafe = "unsafe",
        NameTaken = "nameTaken", BinEmptied = "binEmptied", FolderGone = "folderGone";

    /// <summary>Target types: the items to move, and the items to put back.</summary>
    public const string FilesType = "files", PutBackType = "files_put_back";

    /// <summary>Item states on the operation (op.itemList.items[].state).</summary>
    public const string Moved = "moved", InUse = "inuse", Gone = "gone", LeftOut = "leftOut", Deleted = "deleted", Failed = "failed",
        NotRun = "notRun", Restored = "restored";

    // Words. The design's (RecycleBinChange) where it has them; the rest are placeholders that need a design.
    public const string UndoLine = "You can put them back from the Recycle Bin.";
    public const string DoneText = "Moved to the Recycle Bin.";
    public const string PartialText = "Some items couldn’t be moved.";
    public const string NoneText = "Nothing was moved.";
    public const string ProtectedSentence = "Optimus only removes things inside your own folders and temporary files, never a whole folder like Downloads, Windows or other programs’ folders.";
    public const string CloudSentence = "It’s kept in OneDrive or another cloud folder, so removing it here would remove it everywhere.";
    public const string NoBinSentence = "This drive has no Recycle Bin, and Optimus never deletes things for good.";
    /// <summary>Needs a design: the plan-level sentence when every item is left out as unsafe (the design has only the item line).</summary>
    public const string UnsafeSentence = "Optimus can’t move these safely.";
    /// <summary>Needs a design: an item Windows deleted for good although Optimus asked for the Recycle Bin.</summary>
    public const string DeletedText = "Windows deleted an item for good instead of moving it to the Recycle Bin, so Optimus stopped.";
    /// <summary>Needs a design: the receipt of a put back.</summary>
    public const string PutBackText = "Put back from the Recycle Bin.";
    /// <summary>Where an item in the temporary folder is ("where" in the item list; RemovalWords).</summary>
    public const string TempPlace = "Temporary files";
    /// <summary>Needs a design: the one summary row older views show (the item list carries the detail).</summary>
    public const string RowLabel = "Items", RowAfter = "In the Recycle Bin", PutBackRowAfter = "Put back";

    private static readonly string[] FileSystems = ["NTFS", "ReFS"];
    private const FileAttributes CloudAttributes = (FileAttributes)0x400000 | (FileAttributes)0x40000 | FileAttributes.Offline
        | (FileAttributes)0x80000 | (FileAttributes)0x100000; // RECALL_ON_DATA_ACCESS, RECALL_ON_OPEN, OFFLINE, PINNED, UNPINNED

    private readonly Func<DateTimeOffset> _now = clock ?? (() => DateTimeOffset.UtcNow);

    public string ActionId => Id;
    public string Version => "1.0.0";
    public string Label => "Move to the Recycle Bin";
    public string Privilege => "none";
    public bool SupportsUndo => true;
    public string Kind => "setting";
    public string Group => "storage";
    public string What => "Moves the listed files and folders from your own folders to the Recycle Bin. You can put them back from there.";
    public IReadOnlyList<string> Flags => [];
    public bool TakesLease => false;
    public string? TargetKind => "file or folder from Biggest folders and files";

    public JsonObject? ParameterSchema => new()
    {
        ["type"] = "object", ["required"] = new JsonArray("items"), ["additionalProperties"] = false,
        ["properties"] = new JsonObject
        {
            ["items"] = new JsonObject
            {
                ["type"] = "array", ["minItems"] = 1, ["maxItems"] = MaxItems,
                ["description"] = "Each item is {targetRef: {evidenceId}} of an item from Biggest folders and files.",
                ["items"] = new JsonObject { ["type"] = "object", ["required"] = new JsonArray("targetRef") },
            },
        },
    };

    public Task<ActionResolution> ResolveAsync(ActionRequest request, CancellationToken ct) => Task.Run(() => Resolve(request), ct);
    public Task<JsonObject> ReadTargetAsync(JsonObject target, CancellationToken ct) => Task.Run(() => ReadTarget(target), ct);
    public Task<ActionOutcome> ExecuteAsync(ActionExecution execution, IProgress<string>? progress, CancellationToken ct) =>
        Task.Run(() => Execute(execution, progress, ct), CancellationToken.None);

    /// <summary>Undo goes item by item through <see cref="PutBackRequest"/> (the engine's item-list path); a whole-target undo is not used.</summary>
    public ActionRequest? UndoRequest(JsonObject target, JsonObject before) => null;

    // ---------------------------------------------------------------- resolve

    /// <summary>One item to check: its number in the plan (0 before it has one), the path, the pin (null: pin it now), names.</summary>
    private sealed record Wanted(int N, string Path, JsonObject? Pin, string? Used, string? Ref, bool IdentityOnly = false);

    /// <summary>What one check found: the final path and facts when eligible, or the left-out reason (and whether it is gone).</summary>
    private sealed record Checked(string? Reason, bool IsGone, string Path, string Name, PlaceCheck? Place, ItemFacts? Facts, long Size, int Files, VolumeFacts? Volume);

    internal ActionResolution Resolve(ActionRequest r)
    {
        if (r.ActionId != Id) return ActionResolution.Ineligible("wrong_action", "This request is for a different action.");
        if (r.Undo) return ResolvePutBack(r);
        List<Wanted> wanted;
        if (r.Recheck || r.Retry)
        {
            if (r.Target?["type"]?.GetValue<string>() != FilesType || r.Target["items"] is not JsonArray stored || stored.Count is 0 or > MaxItems)
                return ActionResolution.Ineligible("invalid_arguments", "This change needs its list of items.");
            wanted = [];
            foreach (var node in stored)
                if (node is JsonObject item && Str(item["path"]) is { } path)
                    wanted.Add(new Wanted(Int(item["n"]), path, item, Str(item["used"]), Str(item["ref"]), IdentityOnly: r.Retry));
                else return ActionResolution.Ineligible("invalid_arguments", "This change needs its list of items.");
        }
        else
        {
            if (ParametersError(r.Parameters) is { } error) return error;
            var count = r.Parameters!["items"]!.AsArray().Count;
            if (count > MaxItems) return ActionResolution.Ineligible("too_large", $"At most {MaxItems} items can be moved in one change.");
            if (r.Items is not { } evidence || evidence.Count != count)
                return ActionResolution.Ineligible(ActionService.UnknownTarget, "Optimus can't match those items to evidence from this report or task.");
            wanted = [];
            foreach (var e in evidence)
            {
                if (e.CollectorId != EvidenceCollector || !e.Subject.StartsWith(ItemSubject, StringComparison.Ordinal) || Str(e.Value["path"]) is not { } path)
                    return ActionResolution.Ineligible(ActionService.UnknownTarget, "That isn't a file or folder from Biggest folders and files.");
                wanted.Add(new Wanted(0, path, null, Str(e.Value["lastAccess"]), e.EvidenceId));
            }
        }

        var places = fs.Places();
        var reserved = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        var eligible = new List<(Wanted W, Checked C)>();
        var leftOut = new JsonArray();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var w in wanted)
        {
            var c = Check(w.Path, w.IdentityOnly ? IdentityOf(w.Pin) : w.Pin, places, reserved);
            if (c.Reason is null && !seen.Add(c.Path)) continue; // the same item twice: once
            // An item inside another item of this list would go with it: left out.
            if (c.Reason is null && eligible.Any(x => Inside(c.Path, x.C.Path) || Inside(x.C.Path, c.Path))) c = c with { Reason = Unsafe };
            if (c.Reason is not null)
            {
                leftOut.Add(new JsonObject { ["name"] = c.Name, ["reason"] = c.Reason });
                continue;
            }
            reserved[c.Volume!.Root] = reserved.GetValueOrDefault(c.Volume.Root) + c.Size;
            eligible.Add((w, c));
        }

        if (r.Recheck)
        {
            // At approval: the plan as approved runs when at least one of its items still holds its pin (the others are left out
            // when their turn comes); nothing left → stale.
            if (eligible.Count == 0) return ActionResolution.Ineligible("stale_plan", "The items changed since the preview. Preview again.");
            return Resolution(r.Target!["items"]!.AsArray().OfType<JsonObject>().Select(i => (JsonObject)i.DeepClone()).ToList(), null, putBack: false);
        }

        var items = new List<JsonObject>();
        for (var i = 0; i < eligible.Count; i++)
        {
            var (w, c) = eligible[i];
            items.Add(new JsonObject
            {
                ["n"] = i + 1, ["name"] = c.Name, ["path"] = c.Path, ["kind"] = c.Facts!.IsFolder ? "folder" : "file",
                ["place"] = PlaceText(c.Place!, places.Names), ["known"] = c.Place!.FolderKey, ["knownPath"] = c.Place.FolderPath,
                ["size"] = c.Size, ["files"] = c.Facts.IsFolder ? c.Files : null,
                ["changed"] = Iso(c.Facts.LastWriteUtc), ["used"] = w.Used,
                ["fileId"] = c.Facts.FileId, ["volume"] = c.Volume!.Root, ["ref"] = w.Ref,
            });
        }
        var list = ItemList("recycle", items, leftOut);
        if (items.Count == 0)
        {
            var reason = MostCommon(leftOut);
            var (code, message) = reason switch
            {
                Protected => ("protected", ProtectedSentence),
                Cloud => ("cloud_synced", CloudSentence),
                NoBin => ("no_recycle_bin", NoBinSentence),
                _ => ("unsafe_item", UnsafeSentence),
            };
            return ActionResolution.Ineligible(code, message) with { ItemList = list };
        }
        return Resolution(items, list, putBack: false);
    }

    private ActionResolution Resolution(List<JsonObject> items, JsonObject? list, bool putBack)
    {
        var paths = items.Select(i => Str(i["path"])!).ToList();
        var target = new JsonObject
        {
            ["type"] = putBack ? PutBackType : FilesType, ["id"] = Digest(string.Join("|", paths.Select(p => p.ToUpperInvariant()))),
            ["label"] = Count(items.Count), ["items"] = new JsonArray([.. items.Select(i => (JsonNode)i.DeepClone())]),
        };
        var total = items.Sum(i => i["size"]?.GetValue<long>() ?? 0);
        var (from, to) = putBack ? ("bin", "place") : ("place", "bin");
        return new ActionResolution(true, target, AtAll(items, from), AtAll(items, to),
            [new PlanRow(RowLabel, $"{Count(items.Count)} · {EmptyRecycleBinHandler.Size(total)}", putBack ? PutBackRowAfter : RowAfter)],
            [], [], putBack ? null : UndoLine,
            Resources: [.. paths.Select(p => "file:" + p.ToLowerInvariant()), EmptyRecycleBinHandler.Resource],
            UndoSupported: putBack ? false : null, ItemList: list);
    }

    private static JsonObject AtAll(IEnumerable<JsonObject> items, string at) =>
        new() { ["items"] = new JsonArray([.. items.Select(i => (JsonNode)new JsonObject { ["n"] = i["n"]?.DeepClone(), ["at"] = at })]) };

    /// <summary>plan.itemList: what the user sees of each item (never the path), and the left-out ones with their reason.</summary>
    private static JsonObject ItemList(string kind, IEnumerable<JsonObject> items, JsonArray leftOut) => new()
    {
        ["kind"] = kind,
        ["items"] = new JsonArray([.. items.Select(i => (JsonNode)new JsonObject
        {
            ["n"] = i["n"]?.DeepClone(), ["name"] = i["name"]?.DeepClone(), ["kind"] = i["kind"]?.DeepClone(), ["place"] = i["place"]?.DeepClone(),
            ["size"] = i["size"]?.DeepClone(), ["files"] = i["files"]?.DeepClone(), ["changed"] = i["changed"]?.DeepClone(), ["used"] = i["used"]?.DeepClone(),
        })]),
        ["leftOut"] = leftOut.DeepClone(),
        ["totalBytes"] = items.Sum(i => i["size"]?.GetValue<long>() ?? 0),
    };

    private static ActionResolution? ParametersError(JsonObject? p)
    {
        var bad = ActionResolution.Ineligible("invalid_arguments", "This change takes items: [{targetRef}].");
        if (p is null || p.Count != 1 || p["items"] is not JsonArray items || items.Count == 0) return bad;
        foreach (var node in items)
            if (node is not JsonObject o || o.Count != 1 || o["targetRef"] is not JsonObject tr || tr.Count != 1 || Str(tr["evidenceId"]) is null) return bad;
        return null;
    }

    /// <summary>A retried item keeps its path and identity; its size and last change are pinned again from live state.</summary>
    private static JsonObject? IdentityOf(JsonObject? pin) => pin is null ? null : new JsonObject { ["path"] = pin["path"]?.DeepClone(), ["fileId"] = pin["fileId"]?.DeepClone() };

    /// <summary>
    /// The checks for one item to move, from live state (decisions a, d, e): protected place, then cloud, then no Recycle Bin,
    /// then unsafe (link, system file, hard links, long path, unreadable, changed against <paramref name="pin"/>).
    /// <paramref name="reserved"/>: bytes already planned for the bin per volume.
    /// </summary>
    private Checked Check(string raw, JsonObject? pin, KnownPlaces places, Dictionary<string, long> reserved)
    {
        var rawName = Leaf(raw);
        var final = fs.FinalPath(raw);
        if (final is null) return new Checked(Unsafe, true, raw, rawName, null, null, 0, 0, null);
        var name = Leaf(final);
        Checked Out(string reason) => new(reason, false, final, name, null, null, 0, 0, null);
        if (ProtectedTargets.NormalPlace(final) is null) return Out(Protected);
        var place = ProtectedTargets.FilePlace(final, places);
        if (!place.Allowed) return Out(Protected);

        bool cloud = false, unsafeItem = final.Length >= MaxOwnPath, noBin = false;
        var facts = fs.Facts(final);
        if (facts is null) return Out(Unsafe);
        cloud |= (facts.Attributes & CloudAttributes) != 0;
        unsafeItem |= facts.Attributes.HasFlag(FileAttributes.ReparsePoint) || facts.Attributes.HasFlag(FileAttributes.System) || (!facts.IsFolder && facts.Links > 1);
        // Every folder from the item's parent up to and including the known folder.
        for (var dir = Path.GetDirectoryName(final); dir is not null; dir = Path.GetDirectoryName(dir))
        {
            var up = fs.Facts(dir);
            if (up is null) { unsafeItem = true; break; }
            cloud |= (up.Attributes & CloudAttributes) != 0;
            unsafeItem |= up.Attributes.HasFlag(FileAttributes.ReparsePoint);
            if (string.Equals(dir.TrimEnd('\\'), place.FolderPath!.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) break;
        }
        cloud |= fs.UnderSyncRoot(final);
        long size = facts.Size;
        var files = 0;
        if (facts.IsFolder)
        {
            var scan = fs.Scan(final, ScanCap);
            if (scan is null) unsafeItem = true;
            else
            {
                cloud |= scan.Cloud;
                unsafeItem |= scan.Link || scan.Capped;
                size = scan.Bytes;
                files = scan.Files;
            }
        }
        var volume = fs.Volume(final);
        string? noBinWhy = null; // the log's fixed key for what decided noRecycleBin
        if (volume is null) noBinWhy = "no_volume";
        else if (volume.DriveType != "fixed") noBinWhy = "drive_type";
        else if (volume.Substituted) noBinWhy = "substituted";
        else if (!FileSystems.Contains(volume.FileSystem, StringComparer.OrdinalIgnoreCase)) noBinWhy = "file_system";
        else
        {
            var bin = fs.Bin(volume);
            if (bin is null) noBinWhy = "no_bin_facts";
            else if (bin.NukeOnDelete) noBinWhy = "nuke_on_delete";
            else if (bin.PolicyOff) noBinWhy = "policy_off";
            else if (bin.UsedBytes is null) noBinWhy = "used_unknown";
            else
            {
                // The item must fit what the bin still holds on this drive, after the items before it in this plan; a bin of
                // size 0 deletes for good.
                var capacity = BinCapacityBytes(bin, volume);
                var room = capacity - bin.UsedBytes.Value - reserved.GetValueOrDefault(volume.Root);
                var source = BinCapacitySource(bin);
                if (capacity <= 0) noBinWhy = "capacity_zero source=" + source;
                else if (size > room) noBinWhy = string.Create(CultureInfo.InvariantCulture, $"too_big source={source} bytes={size} roomBytes={Math.Max(0, room)}");
            }
        }
        if (noBinWhy is not null)
        {
            noBin = true;
            AppLog.Current.Info($"files: no recycle bin for an item reason={NoBin} why={noBinWhy}");
        }
        if (pin is not null && !Holds(pin, final, facts, size, files)) unsafeItem = true;

        var reason = cloud ? Cloud : noBin ? NoBin : unsafeItem ? Unsafe : null;
        return new Checked(reason, false, final, name, place, facts, size, files, volume);
    }

    /// <summary>
    /// The bin's size on a drive in bytes: the policy's percent of the drive when set, else the drive's MaxCapacity (MiB), else
    /// Windows' default for the drive's size (<see cref="DefaultBinMb"/>).
    /// </summary>
    /// <summary>Which value set the bin's size (the order of <see cref="BinCapacityBytes"/>): policy_percent, max_capacity or default.</summary>
    internal static string BinCapacitySource(BinFacts bin) => bin.PolicyPercent is not null ? "policy_percent" : bin.MaxCapacityMb is not null ? "max_capacity" : "default";

    internal static long BinCapacityBytes(BinFacts bin, VolumeFacts volume)
    {
        if (bin.PolicyPercent is { } percent) return Math.Max(0, volume.TotalBytes) / 100 * Math.Clamp(percent, 0, 100);
        if (bin.MaxCapacityMb is { } mb) return Math.Max(0, mb) << 20;
        return DefaultBinMb(volume.TotalBytes) << 20;
    }

    /// <summary>
    /// Windows' default bin size when the drive has no MaxCapacity value: 10% of the first 40 GiB plus 5% of the rest, in whole
    /// MiB (not documented by Microsoft; it matched two drives to the MiB in the research, second-delivery answers E1-3).
    /// </summary>
    internal static long DefaultBinMb(long volumeBytes)
    {
        const long FirstMb = 40L * 1024;
        var mb = Math.Max(0, volumeBytes) >> 20;
        return mb <= FirstMb ? mb / 10 : FirstMb / 10 + (mb - FirstMb) / 20;
    }

    /// <summary>The item still is what was pinned: path, file identity, and (for a full pin) size, last change and file count.</summary>
    private static bool Holds(JsonObject pin, string final, ItemFacts facts, long size, int files)
    {
        if (!string.Equals(Str(pin["path"]), final, StringComparison.OrdinalIgnoreCase) || Str(pin["fileId"]) != facts.FileId) return false;
        if (pin["size"] is null) return true; // identity only (Try again)
        return pin["size"]?.GetValue<long>() == size && Str(pin["changed"]) == Iso(facts.LastWriteUtc)
            && (pin["files"] is null ? !facts.IsFolder : pin["files"]!.GetValue<int>() == files);
    }

    // ---------------------------------------------------------------- execute

    internal ActionOutcome Execute(ActionExecution ex, IProgress<string>? progress, CancellationToken ct)
    {
        if (Str(ex.Target["type"]) == PutBackType) return ExecutePutBack(ex, progress, ct);
        var items = (ex.Target["items"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        var places = fs.Places();
        var reserved = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        var states = new JsonArray();
        var records = new JsonArray();
        var leftOut = new JsonArray();
        var stopped = false;
        var done = 0;
        foreach (var item in items)
        {
            var n = Int(item["n"]);
            string state;
            if (stopped || ct.IsCancellationRequested) state = NotRun;
            else
            {
                // The pin, checked again right before this item's write.
                var c = Check(Str(item["path"]) ?? "", item, places, reserved);
                if (c.IsGone) state = Gone;
                else if (c.Reason is not null)
                {
                    state = LeftOut;
                    leftOut.Add(new JsonObject { ["name"] = Str(item["name"]) ?? c.Name, ["reason"] = c.Reason });
                }
                else
                {
                    var attempt = shell.Recycle(c.Path, at => StillSame(c, at));
                    switch (attempt.Kind)
                    {
                        case RecycleKind.Moved when fs.Facts(c.Path) is null && attempt.BinPath is { } binPath && fs.Facts(binPath) is not null:
                            state = Moved;
                            reserved[c.Volume!.Root] = reserved.GetValueOrDefault(c.Volume.Root) + c.Size;
                            records.Add(new JsonObject
                            {
                                ["n"] = n, ["path"] = c.Path, ["bin"] = binPath, ["size"] = c.Size, ["deletedAt"] = _now().UtcDateTime.ToString("o", CultureInfo.InvariantCulture),
                                ["volume"] = c.Volume.Root, ["known"] = item["known"]?.DeepClone(), ["knownPath"] = item["knownPath"]?.DeepClone(),
                                ["name"] = item["name"]?.DeepClone(), ["kind"] = item["kind"]?.DeepClone(), ["place"] = item["place"]?.DeepClone(),
                                ["files"] = item["files"]?.DeepClone(), ["changed"] = item["changed"]?.DeepClone(), ["used"] = item["used"]?.DeepClone(),
                            });
                            break;
                        case RecycleKind.DeletedForGood:
                            state = Deleted;
                            stopped = true; // reported as it is, never verified, and nothing after it runs
                            AppLog.Current.Warn(string.Create(CultureInfo.InvariantCulture,
                                $"files: item deleted permanently reason=deleted_permanently n={n} bytes={c.Size} hr=0x{attempt.Hr:X8}"), ErrorSites.FilesDeletedPermanently);
                            break;
                        case RecycleKind.NotRecyclable:
                            state = LeftOut;
                            leftOut.Add(new JsonObject { ["name"] = Str(item["name"]) ?? c.Name, ["reason"] = NoBin });
                            AppLog.Current.Warn(string.Create(CultureInfo.InvariantCulture,
                                $"files: recycle refused by the sink reason={NoBin} n={n} hr=0x{attempt.Hr:X8}"), ErrorSites.FilesNotRecyclable);
                            break;
                        case RecycleKind.Changed:
                            state = LeftOut;
                            leftOut.Add(new JsonObject { ["name"] = Str(item["name"]) ?? c.Name, ["reason"] = Unsafe });
                            AppLog.Current.Warn(string.Create(CultureInfo.InvariantCulture,
                                $"files: recycle stopped at the delete reason=changed n={n} hr=0x{attempt.Hr:X8}"), ErrorSites.FilesChangedAtDelete);
                            break;
                        case RecycleKind.InUse: state = InUse; break;
                        case RecycleKind.Gone: state = Gone; break;
                        default:
                            state = Failed;
                            AppLog.Current.Warn(string.Create(CultureInfo.InvariantCulture,
                                $"files: recycle failed reason=failed kind={attempt.Kind} n={n} hr=0x{attempt.Hr:X8}"), ErrorSites.FilesRecycleFailed);
                            break;
                    }
                }
            }
            var row = new JsonObject { ["n"] = n, ["state"] = state };
            states.Add(row);
            done++;
            ex.ItemDone?.Invoke((JsonObject)row.DeepClone());
            progress?.Report($"{done} of {items.Count}");
        }
        return Ended(Outcome(states, leftOut, records, items.Count, putBack: false), "recycle", states, leftOut.Count,
            records.OfType<JsonObject>().Sum(r => Long(r["size"])));
    }

    /// <summary>The run's end in the developer log: state, code and counts only (never a name or a path).</summary>
    private static ActionOutcome Ended(ActionOutcome o, string what, JsonArray states, int leftOut, long bytes)
    {
        var list = states.OfType<JsonObject>().Select(s => Str(s["state"])).ToList();
        AppLog.Current.Info(string.Create(CultureInfo.InvariantCulture,
            $"files: {what} ended state={o.State} reason={o.Code ?? "none"} done={list.Count(s => s is Moved or Restored)} of={list.Count} leftOut={leftOut} bytes={bytes}"),
            ErrorSites.FilesRunEnded);
        return o;
    }

    private static ActionOutcome Outcome(JsonArray states, JsonArray leftOut, JsonArray records, int total, bool putBack)
    {
        var list = states.OfType<JsonObject>().Select(s => Str(s["state"])).ToList();
        var good = putBack ? Restored : Moved;
        var ok = list.Count(s => s == good);
        var observed = new JsonObject { ["items"] = states, ["leftOut"] = leftOut, ["records"] = records };
        if (list.Contains(Deleted))
            return new ActionOutcome("indeterminate", observed, DeletedText, "deleted_permanently", DeletedText);
        if (ok == total && total > 0) return new ActionOutcome("verified", observed, putBack ? PutBackText : DoneText);
        if (ok > 0) return new ActionOutcome("partial", observed, PartialText, "partial", PartialText);
        string code;
        if (putBack)
            code = list.FirstOrDefault(s => s is NameTaken or BinEmptied or FolderGone) switch
            {
                NameTaken => "name_taken", BinEmptied => "bin_emptied", FolderGone => "folder_gone", _ => "not_put_back",
            };
        else code = list.All(s => s is Gone or LeftOut) ? "stale_plan" : list.Contains(InUse) ? "in_use" : "not_moved";
        return new ActionOutcome("failed", observed, NoneText, code, NoneText);
    }

    internal JsonObject ReadTarget(JsonObject target)
    {
        var putBack = Str(target["type"]) == PutBackType;
        var items = new JsonArray();
        foreach (var item in (target["items"] as JsonArray ?? []).OfType<JsonObject>())
        {
            // Only what can be seen: the item at its place or not (moving), its bin item there or not (putting back). Never the
            // other side, so a crash in the middle never reads back as done (reconcile ends unclear, or failed when nothing moved).
            var at = putBack
                ? (Str(item["bin"]) is { } bin && fs.Facts(bin) is not null ? "bin" : "missing")
                : (Str(item["path"]) is { } path && fs.Facts(path) is not null ? "place" : "missing");
            items.Add(new JsonObject { ["n"] = item["n"]?.DeepClone(), ["at"] = at });
        }
        return new JsonObject { ["items"] = items };
    }

    // ---------------------------------------------------------------- put back (undo)

    public ActionRequest? PutBackRequest(JsonObject target, JsonArray records, IReadOnlyList<int>? wanted)
    {
        var picked = records.OfType<JsonObject>().Where(r => wanted is null || wanted.Contains(Int(r["n"]))).Select(r => (JsonObject)r.DeepClone()).ToList();
        if (picked.Count == 0) return null;
        return new ActionRequest(Id, new JsonObject
        {
            ["type"] = PutBackType, ["id"] = Digest(string.Join("|", picked.Select(p => Str(p["bin"])))), ["label"] = Count(picked.Count),
            ["items"] = new JsonArray([.. picked]),
        }, null, null) { Undo = true };
    }

    public ActionRequest? RetryRequest(JsonObject target, JsonArray items)
    {
        var again = items.OfType<JsonObject>().Where(s => Str(s["state"]) is InUse or Failed or NotRun or LeftOut).Select(s => Int(s["n"])).ToHashSet();
        var picked = (target["items"] as JsonArray ?? []).OfType<JsonObject>().Where(i => again.Contains(Int(i["n"]))).Select(i => (JsonObject)i.DeepClone()).ToList();
        if (Str(target["type"]) != FilesType || picked.Count == 0) return null;
        var refs = picked.Select(i => Str(i["ref"])).ToList();
        var parameters = refs.All(x => x is not null)
            ? new JsonObject { ["items"] = new JsonArray([.. refs.Select(x => (JsonNode)new JsonObject { ["targetRef"] = new JsonObject { ["evidenceId"] = x } })]) }
            : null;
        return new ActionRequest(Id, new JsonObject { ["type"] = FilesType, ["id"] = target["id"]?.DeepClone(), ["label"] = Count(picked.Count), ["items"] = new JsonArray([.. picked]) },
            parameters, null) { Retry = true };
    }

    /// <summary>One item to put back: the refusal reason (put-back states, or protected / unsafe), and whether its folder must be made.</summary>
    private sealed record PutBackCheck(string? Reason, bool CreateParent);

    private PutBackCheck CheckPutBack(JsonObject item, KnownPlaces places)
    {
        var path = Str(item["path"]);
        var bin = Str(item["bin"]);
        var known = Str(item["known"]);
        if (path is null || bin is null || known is null) return new(Unsafe, false);
        var place = ProtectedTargets.FilePlace(path, places);
        if (!place.Allowed || place.FolderKey != known) return new(Protected, false);

        var inBin = fs.Facts(bin);
        if (inBin is null) return new(BinEmptied, false);
        var size = item["size"]?.GetValue<long>() ?? -1;
        var binSize = inBin.IsFolder ? fs.Scan(bin, ScanCap)?.Bytes : inBin.Size;
        if (binSize != size) return new(Unsafe, false);
        // Cross-check 1: Windows' own $I record names the same original path and size (for a folder, its $I size is the
        // folder's total, as the bin item's own count is).
        var info = shell.ReadInfo(bin);
        if (info is null || !string.Equals(info.OriginalPath, path, StringComparison.OrdinalIgnoreCase) || info.Size != size) return new(Unsafe, false);
        // Cross-check 2: the shell's Recycle Bin folder says it came from the same folder, at the same time. Its DateDeleted is
        // the $I time cut to whole seconds; both are compared in UTC.
        var entry = shell.ShellEntry(bin);
        var parent = Path.GetDirectoryName(path);
        if (entry is null || parent is null || !string.Equals(entry.DeletedFrom.TrimEnd('\\'), parent.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)
            || (entry.DeletedAt.UtcDateTime - info.DeletedAt.UtcDateTime).Duration() > ShellTimeTolerance)
            return new(Unsafe, false);
        if (DateTimeOffset.TryParse(Str(item["deletedAt"]), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var recorded)
            && (info.DeletedAt - recorded).Duration() > TimeSpan.FromMinutes(10))
            return new(Unsafe, false);

        if (fs.Facts(path) is not null) return new(NameTaken, false); // never replaced, never renamed
        if (fs.FinalPath(parent) is { } finalParent)
        {
            // The folder is there: it must still be inside the same known folder.
            var again = ProtectedTargets.FilePlace(finalParent.TrimEnd('\\') + "\\" + Leaf(path), places);
            return again.Allowed && again.FolderKey == known ? new(null, false) : new(Protected, false);
        }
        // The folder it came from is gone: made again only inside the same known folder, which must still be there.
        var knownPath = Str(item["knownPath"]);
        return knownPath is not null && fs.FinalPath(knownPath) is not null && ProtectedTargets.FilePlace(parent, places) is { Allowed: true } p && p.FolderKey == known
            ? new(null, true)
            : new(FolderGone, false);
    }

    /// <summary>
    /// §21 review D2: asked by the shell in PreDeleteItem, at the moment Windows removes an item. The item Windows names must be
    /// the checked one (or, for a folder, inside it and not a link); the checked one must still resolve to the same final path
    /// (no link on the way), have the same file ID, not be a link or a hard-linked file, and every folder up to its known
    /// folder must not be a link.
    /// </summary>
    private bool StillSame(Checked c, string? at)
    {
        if (at is null || c.Facts is null || c.Place?.FolderPath is null) return false;
        if (!string.Equals(at.TrimEnd('\\'), c.Path.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
            return c.Facts.IsFolder && at.StartsWith(c.Path.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase)
                && fs.Facts(at) is { } inner && !inner.Attributes.HasFlag(FileAttributes.ReparsePoint);
        if (!string.Equals(fs.FinalPath(c.Path), c.Path, StringComparison.OrdinalIgnoreCase)) return false;
        var now = fs.Facts(c.Path);
        if (now is null || now.FileId != c.Facts.FileId || now.IsFolder != c.Facts.IsFolder || now.Attributes.HasFlag(FileAttributes.ReparsePoint)
            || (!now.IsFolder && now.Links > 1)) return false;
        return NoLinkUpTo(Path.GetDirectoryName(c.Path), c.Place.FolderPath);
    }

    /// <summary>§21 review D3: right before a put back moves anything, the folder chain from the item's parent up to its known
    /// folder has no link, and the parent still resolves to itself.</summary>
    private bool ChainClean(string path, KnownPlaces places)
    {
        var parent = Path.GetDirectoryName(path);
        var place = ProtectedTargets.FilePlace(path, places);
        if (parent is null || !place.Allowed || place.FolderPath is null) return false;
        if (!string.Equals(fs.FinalPath(parent)?.TrimEnd('\\'), parent.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) return false;
        return NoLinkUpTo(parent, place.FolderPath);
    }

    /// <summary>Every folder from <paramref name="dir"/> up to and including <paramref name="known"/> is there and not a link.</summary>
    private bool NoLinkUpTo(string? dir, string known)
    {
        for (; dir is not null; dir = Path.GetDirectoryName(dir))
        {
            var up = fs.Facts(dir);
            if (up is null || up.Attributes.HasFlag(FileAttributes.ReparsePoint)) return false;
            if (string.Equals(dir.TrimEnd('\\'), known.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    private ActionResolution ResolvePutBack(ActionRequest r)
    {
        if (r.Target?["type"]?.GetValue<string>() != PutBackType || r.Target["items"] is not JsonArray stored || stored.Count is 0 or > MaxItems)
            return ActionResolution.Ineligible("not_supported", "This can't be put back.");
        var places = fs.Places();
        var eligible = new List<JsonObject>();
        var leftOut = new JsonArray();
        foreach (var item in stored.OfType<JsonObject>())
        {
            var c = CheckPutBack(item, places);
            if (c.Reason is null) eligible.Add((JsonObject)item.DeepClone());
            else leftOut.Add(new JsonObject { ["n"] = item["n"]?.DeepClone(), ["name"] = item["name"]?.DeepClone(), ["reason"] = c.Reason });
        }
        if (r.Recheck)
            return eligible.Count == 0
                ? ActionResolution.Ineligible("stale_plan", "The items changed since the preview. Preview again.")
                : Resolution([.. stored.OfType<JsonObject>().Select(i => (JsonObject)i.DeepClone())], null, putBack: true);
        var list = ItemList("putBack", eligible, leftOut);
        if (eligible.Count == 0)
        {
            var (code, message) = MostCommon(leftOut) switch
            {
                BinEmptied => ("bin_emptied", "Couldn’t put back: it’s no longer in the Recycle Bin."),
                FolderGone => ("folder_gone", "Couldn’t put back: the folder it came from no longer exists."),
                NameTaken => ("name_taken", "Couldn’t put back: something with the same name is there now. You can restore it from the Recycle Bin yourself."),
                Protected => ("protected", ProtectedSentence),
                _ => ("unsafe_item", UnsafeSentence),
            };
            return ActionResolution.Ineligible(code, message) with { ItemList = list };
        }
        return Resolution(eligible, list, putBack: true);
    }

    private ActionOutcome ExecutePutBack(ActionExecution ex, IProgress<string>? progress, CancellationToken ct)
    {
        var items = (ex.Target["items"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        var places = fs.Places();
        var states = new JsonArray();
        var leftOut = new JsonArray();
        var done = 0;
        foreach (var item in items)
        {
            string state;
            if (ct.IsCancellationRequested) state = NotRun;
            else
            {
                var c = CheckPutBack(item, places);
                if (c.Reason is NameTaken or BinEmptied or FolderGone) state = c.Reason;
                else if (c.Reason is not null)
                {
                    state = LeftOut;
                    leftOut.Add(new JsonObject { ["n"] = item["n"]?.DeepClone(), ["name"] = item["name"]?.DeepClone(), ["reason"] = c.Reason });
                }
                else
                {
                    var path = Str(item["path"])!;
                    var bin = Str(item["bin"])!;
                    var attempt = shell.PutBack(bin, path, c.CreateParent, () => ChainClean(path, places));
                    state = attempt.Kind switch
                    {
                        PutBackKind.Restored when fs.Facts(path) is not null && fs.Facts(bin) is null => Restored,
                        PutBackKind.NameTaken => NameTaken,
                        PutBackKind.BinGone => BinEmptied,
                        PutBackKind.FolderGone => FolderGone,
                        PutBackKind.Changed => LeftOut,
                        _ => Failed,
                    };
                    if (attempt.Kind == PutBackKind.Changed)
                        leftOut.Add(new JsonObject { ["n"] = item["n"]?.DeepClone(), ["name"] = item["name"]?.DeepClone(), ["reason"] = Unsafe });
                    if (state == Failed)
                        AppLog.Current.Warn(string.Create(CultureInfo.InvariantCulture,
                            $"files: put back failed reason=failed kind={attempt.Kind} n={Int(item["n"])} hr=0x{attempt.Hr:X8}"), ErrorSites.FilesPutBackFailed);
                }
            }
            var row = new JsonObject { ["n"] = item["n"]?.DeepClone(), ["state"] = state };
            states.Add(row);
            done++;
            ex.ItemDone?.Invoke((JsonObject)row.DeepClone());
            progress?.Report($"{done} of {items.Count}");
        }
        return Ended(Outcome(states, leftOut, [], items.Count, putBack: true), "put back", states, leftOut.Count,
            items.Zip(states.OfType<JsonObject>()).Where(p => Str(p.Second["state"]) == Restored).Sum(p => Long(p.First["size"])));
    }

    // ---------------------------------------------------------------- helpers

    /// <summary>
    /// "Downloads › Videos to sort" (RemovalWords): the known folder by Windows' display name in the user's language (its English
    /// name when Windows gave none), the folders between (more than two: the first, "…", the last); the temp folder is
    /// "Temporary files".
    /// </summary>
    internal static string PlaceText(PlaceCheck place, IReadOnlyDictionary<string, string>? names = null)
    {
        var known = place.FolderKey is { } key && key != "temp" && names is not null && names.TryGetValue(key, out var shown) && shown.Length > 0 ? shown : place.FolderKey switch
        {
            "downloads" => "Downloads", "desktop" => "Desktop", "documents" => "Documents", "pictures" => "Pictures",
            "videos" => "Videos", "music" => "Music", _ => TempPlace,
        };
        var parts = place.Parts;
        var chain = parts.Count <= 2 ? parts : [parts[0], "…", parts[^1]];
        return string.Join(" › ", [known, .. chain]);
    }

    /// <summary>The reason most items share (ties: protected, cloud, no Recycle Bin, then the rest in the list's order).</summary>
    private static string? MostCommon(JsonArray leftOut)
    {
        string[] order = [Protected, Cloud, NoBin, BinEmptied, FolderGone, NameTaken, Unsafe];
        var reasons = leftOut.OfType<JsonObject>().Select(l => Str(l["reason"]) ?? Unsafe).ToList();
        return reasons.GroupBy(x => x).OrderByDescending(g => g.Count()).ThenBy(g => Array.IndexOf(order, g.Key) is var i and >= 0 ? i : order.Length)
            .Select(g => g.Key).FirstOrDefault();
    }

    private static bool Inside(string path, string root) =>
        path.Length > root.Length + 1 && path.StartsWith(root.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);

    private static string Leaf(string path)
    {
        var trimmed = path.TrimEnd('\\', '/');
        var i = Math.Max(trimmed.LastIndexOf('\\'), trimmed.LastIndexOf('/'));
        return i >= 0 ? trimmed[(i + 1)..] : trimmed;
    }

    private static string Count(int n) => n == 1 ? "1 item" : $"{n} items";
    private static string Iso(DateTime utc) => DateTime.SpecifyKind(utc, DateTimeKind.Utc).ToString("o", CultureInfo.InvariantCulture);
    private static string Digest(string s) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(s)))[..16];
    private static string? Str(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
    private static int Int(JsonNode? n) => n is JsonValue v && v.TryGetValue<int>(out var i) ? i : 0;
    private static long Long(JsonNode? n) => n is JsonValue v && v.TryGetValue<long>(out var l) ? l : 0;
}
