using System.Text;
using OptimizationTool.Engine.Commands;

namespace OptimizationTool.Windows.Commands;

/// <summary>
/// The fixed bootstrap of the command worker (§21.11 item 1; readonly-commands.md §5). powershell.exe is started by its full
/// System32 path with <c>-NoLogo -NoProfile -NonInteractive -ExecutionPolicy RemoteSigned -EncodedCommand &lt;loader&gt;</c>.
/// The loader reads one line from stdin, the host's <see cref="Script"/> in base64, and runs it; the next line is the
/// session's random nonce. Nothing else is ever run as code: every later stdin line is one JSON request (base64 of UTF-8)
/// and every stdout line the host accepts is <c>&lt;nonce&gt; &lt;base64 of UTF-8 JSON&gt;</c>, so the frames are ASCII and
/// any stray output (no nonce) is ignored.
/// <para>Requests: <c>parse {text}</c> → <c>result {ast}</c> (part A's emitter, <see cref="ParseEmitter.Script"/>, run as
/// is); <c>describe {names}</c> → <c>result {commands:[{name, module, base, type, parameters}]}</c> (local Get-Command, for
/// the offered check); <c>run {modules, public, pipeline:[{command, params:[{name, value?}]}], merge, input, maxBytes,
/// width}</c> → <c>line {s}</c>… then <c>end {failed, hadErrors, truncated, error}</c>; <c>quit</c>. A request that cannot be
/// served → <c>error {code, message?}</c>.</para>
/// <para><b>Run:</b> a fresh runspace per request: <c>CreateDefault2</c>, RemoteSigned, no WSMan provider, module
/// autoloading off, the listed System32 modules imported by full path (always Utility and Management: Microsoft's own format
/// views call their commands; and the modules' own dependencies, see <see cref="WorkerCatalog.Dependencies"/>), then the
/// Environment provider's <c>Env:</c> drive removed (the provider stays only while the modules load: Storage's manifest reads
/// <c>$env:windir</c>), every command not in <c>public</c> made Private, no applications or scripts, then <c>NoLanguage</c>. The pipeline is built with <c>AddCommand("Module\Name")</c> (module-qualified, so no alias can
/// stand in; a CommandInfo would lose a module function's own scope) and <c>AddParameter</c>, with
/// <c>Out-String -Stream -Width</c> appended; native output arrives as pipeline <c>input</c>. Lines stream back as they come,
/// cut at <c>maxBytes</c> (UTF-8, one byte per line end), which stops the pipeline.</para>
/// </summary>
internal static class WorkerBootstrap
{
    public const int ProtocolVersion = 1;

    /// <summary>Out-String's width: wide enough that tables are not cut at a console's 80 or 120 columns.</summary>
    public const int Width = 240;

    /// <summary>The only text passed on the command line: read the bootstrap from stdin and run it.</summary>
    public const string Loader =
        "$ErrorActionPreference='Stop';$b=[Console]::In.ReadLine();if(-not $b){exit 3};" +
        ". ([scriptblock]::Create([Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($b))))";

    public static IReadOnlyList<string> Arguments() =>
    [
        "-NoLogo", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "RemoteSigned",
        "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(Loader)),
    ];

    /// <summary>The script sent as the first stdin line (part A's emitter, then the worker loop).</summary>
    public static string Script => ParseEmitter.Script + "\n" + Body;

    /// <summary>The worker's environment: the script runner's from-scratch one with PATH and PSModulePath narrowed to System32.</summary>
    public static IReadOnlyDictionary<string, string> Environment(IReadOnlyDictionary<string, string> baseEnvironment, string systemDirectory)
    {
        var env = new Dictionary<string, string>(baseEnvironment, StringComparer.OrdinalIgnoreCase)
        {
            ["PATH"] = systemDirectory,
            ["PATHEXT"] = ".COM;.EXE",
            ["PSModulePath"] = ModuleFolder(systemDirectory),
        };
        return env;
    }

    /// <summary>The System32 module folder: the only place modules load from.</summary>
    public static string ModuleFolder(string systemDirectory) => Path.Combine(systemDirectory, "WindowsPowerShell", "v1.0", "Modules");

    /// <summary>The Windows PowerShell folder (module bases must be under it).</summary>
    public static string PowerShellFolder(string systemDirectory) => Path.Combine(systemDirectory, "WindowsPowerShell", "v1.0");

    private const string Body = """
        $ErrorActionPreference = 'Stop'
        $ProgressPreference = 'SilentlyContinue'
        $env:PSModulePath = Join-Path ([Environment]::SystemDirectory) 'WindowsPowerShell\v1.0\Modules'
        Add-Type -AssemblyName System.Web.Extensions
        $__oJs = New-Object System.Web.Script.Serialization.JavaScriptSerializer
        $__oJs.MaxJsonLength = [int]::MaxValue
        $__oJs.RecursionLimit = 512
        $__oUtf8 = New-Object System.Text.UTF8Encoding $false
        $__oOut = [Console]::Out
        $__oNonce = [Console]::In.ReadLine()
        if (-not $__oNonce) { exit 4 }
        $__oBegin = ([powershell].GetMethods() | Where-Object { $_.Name -eq 'BeginInvoke' -and $_.IsGenericMethodDefinition -and $_.GetGenericArguments().Count -eq 2 -and $_.GetParameters().Count -eq 2 }).MakeGenericMethod([psobject], [psobject])

        function __oSend($obj) {
          $b = [Convert]::ToBase64String($__oUtf8.GetBytes($__oJs.Serialize($obj)))
          $__oOut.Write($__oNonce + ' ' + $b + "`n")
          $__oOut.Flush()
        }

        function __oEmit($st, [string]$s) {
          if ($st.cut) { return }
          $s = $s.TrimEnd()
          $n = [long]($__oUtf8.GetByteCount($s) + 1)
          if ($st.used + $n -gt $st.max) { $st.cut = $true; return }
          $st.used = $st.used + $n
          __oSend @{ t = 'line'; s = $s }
        }

        function __oVal($v) {
          if ($v -is [System.Collections.Generic.IDictionary[string, object]]) {
            if ($v.Count -eq 1 -and $v.ContainsKey('$datetime')) { return [datetime]::Parse([string]$v['$datetime'], [System.Globalization.CultureInfo]::InvariantCulture, [System.Globalization.DateTimeStyles]::RoundtripKind) }
            if ($v.Count -eq 1 -and $v.ContainsKey('$timespan')) { return [timespan]::ParseExact([string]$v['$timespan'], 'c', [System.Globalization.CultureInfo]::InvariantCulture) }
            $h = @{}
            foreach ($k in $v.Keys) { $h[[string]$k] = __oVal $v[$k] }
            return $h
          }
          if ($v -is [object[]] -or $v -is [System.Collections.ArrayList]) {
            $a = New-Object 'object[]' $v.Count
            for ($i = 0; $i -lt $v.Count; $i++) { $a[$i] = __oVal $v[$i] }
            return ,$a
          }
          return $v
        }

        function __oDescribe($req) {
          $list = [System.Collections.Generic.List[object]]::new()
          foreach ($n in $req['names']) {
            $name = [string]$n
            if ($name.IndexOfAny([char[]]'*?[]') -ge 0) { continue }
            $c = $null
            try { $c = Get-Command -Name $name -CommandType Cmdlet, Function -ErrorAction Stop | Select-Object -First 1 } catch { $c = $null }
            if ($null -eq $c) { continue }
            $pl = [System.Collections.Generic.List[string]]::new()
            $ok = $true
            try { foreach ($k in $c.Parameters.Keys) { $pl.Add([string]$k) } } catch { $ok = $false }
            if (-not $ok) { continue }
            $base = $null
            $path = $null
            if ($null -ne $c.Module) {
              $root = Get-Module -Name $c.ModuleName -ErrorAction SilentlyContinue | Select-Object -First 1
              if ($null -eq $root) { $root = $c.Module }
              $base = [string]$root.ModuleBase
              $cand = Join-Path $base ([string]$root.Name + '.psd1')
              if (Test-Path -LiteralPath $cand -PathType Leaf) { $path = [string]$cand }
              elseif ([string]$root.Path -match '\.ps[dm]1$') { $path = [string]$root.Path }
            }
            $list.Add(@{ name = [string]$c.Name; module = [string]$c.ModuleName; base = $base; path = $path; type = [string]$c.CommandType; parameters = $pl })
          }
          __oSend @{ t = 'result'; commands = $list }
        }

        function __oRun($req) {
          $st = @{ used = 0L; max = [long]$req['maxBytes']; cut = $false }
          $rs = $null
          $ps = $null
          $sent = $false
          try {
            $iss = [System.Management.Automation.Runspaces.InitialSessionState]::CreateDefault2()
            $iss.ExecutionPolicy = [Microsoft.PowerShell.ExecutionPolicy]::RemoteSigned
            $iss.Providers.Remove('WSMan', $null)
            $iss.Variables.Add((New-Object System.Management.Automation.Runspaces.SessionStateVariableEntry('PSModuleAutoLoadingPreference', [System.Management.Automation.PSModuleAutoLoadingPreference]::None, '')))
            $mods = New-Object 'System.Collections.Generic.List[string]'
            foreach ($m in $req['modules']) { $mods.Add([string]$m) }
            if ($mods.Count -gt 0) { $iss.ImportPSModule($mods.ToArray()) }
            $rs = [runspacefactory]::CreateRunspace($iss)
            $rs.Open()
            # The Environment provider served the modules' own manifests while they loaded (Storage reads $env:windir); now its drive goes.
            foreach ($d in @($rs.SessionStateProxy.Drive.GetAllForProvider('Environment'))) { $rs.SessionStateProxy.Drive.Remove([string]$d.Name, $true, 'Global') }
            $ic = $rs.SessionStateProxy.InvokeCommand
            $pub = New-Object 'System.Collections.Generic.HashSet[string]' ([StringComparer]::OrdinalIgnoreCase)
            foreach ($n in $req['public']) { [void]$pub.Add([string]$n) }
            foreach ($c in @($ic.GetCommands('*', [System.Management.Automation.CommandTypes]::All, $true))) {
              $ty = [string]$c.CommandType
              if ($ty -eq 'Application' -or $ty -eq 'ExternalScript') { continue }
              if (($ty -eq 'Cmdlet' -or $ty -eq 'Function') -and $pub.Contains([string]$c.ModuleName + '\' + [string]$c.Name)) { continue }
              $c.Visibility = [System.Management.Automation.SessionStateEntryVisibility]::Private
            }
            $rs.SessionStateProxy.Applications.Clear()
            $rs.SessionStateProxy.Scripts.Clear()
            $rs.SessionStateProxy.LanguageMode = [System.Management.Automation.PSLanguageMode]::NoLanguage
            $ps = [powershell]::Create()
            $ps.Runspace = $rs
            foreach ($el in $req['pipeline']) {
              [void]$ps.AddCommand([string]$el['command'])
              foreach ($p in $el['params']) {
                if ($p.ContainsKey('value')) { [void]$ps.AddParameter([string]$p['name'], (__oVal $p['value'])) }
                else { [void]$ps.AddParameter([string]$p['name']) }
              }
              if ($req['merge']) {
                $cmds = $ps.Commands.Commands
                $cmds[$cmds.Count - 1].MergeMyResults([System.Management.Automation.Runspaces.PipelineResultTypes]::Error, [System.Management.Automation.Runspaces.PipelineResultTypes]::Output)
              }
            }
            [void]$ps.AddCommand('Microsoft.PowerShell.Utility\Out-String').AddParameter('Stream').AddParameter('Width', [int]$req['width'])
            $out = [System.Management.Automation.PSDataCollection[psobject]]::new()
            $in = $null
            if ($null -ne $req['input']) {
              $in = [System.Management.Automation.PSDataCollection[psobject]]::new()
              foreach ($l in $req['input']) { $in.Add([string]$l) }
              $in.Complete()
            }
            $async = $__oBegin.Invoke($ps, [object[]]@($in, $out))
            while (-not $async.IsCompleted) {
              foreach ($o in $out.ReadAll()) { __oEmit $st ([string]$o) }
              if ($st.cut) { $ps.Stop(); break }
              [void]$async.AsyncWaitHandle.WaitOne(40)
            }
            $failed = $null
            try { [void]$ps.EndInvoke($async) } catch { if (-not $st.cut) { $failed = $_.Exception } }
            foreach ($o in $out.ReadAll()) { __oEmit $st ([string]$o) }
            foreach ($w in $ps.Streams.Warning) { __oEmit $st ('WARNING: ' + [string]$w.Message) }
            foreach ($e in $ps.Streams.Error) { __oEmit $st ([string]$e) }
            $msg = $null
            if ($null -ne $failed) {
              $x = $failed
              while (($x -is [System.Management.Automation.MethodInvocationException] -or $x -is [System.Reflection.TargetInvocationException]) -and $null -ne $x.InnerException) { $x = $x.InnerException }
              $msg = [string]$x.Message
              __oEmit $st $msg
            }
            $sent = $true
            __oSend @{ t = 'end'; failed = ($null -ne $failed); hadErrors = [bool]($ps.Streams.Error.Count -gt 0); truncated = [bool]$st.cut; error = $msg }
          } catch {
            if (-not $sent) {
              $x = $_.Exception
              while (($x -is [System.Management.Automation.MethodInvocationException] -or $x -is [System.Reflection.TargetInvocationException]) -and $null -ne $x.InnerException) { $x = $x.InnerException }
              $msg = [string]$x.Message
              __oEmit $st $msg
              __oSend @{ t = 'end'; failed = $true; hadErrors = $true; truncated = [bool]$st.cut; error = $msg }
            }
          } finally {
            if ($null -ne $ps) { $ps.Dispose() }
            if ($null -ne $rs) { $rs.Dispose() }
          }
        }

        __oSend @{ t = 'hello'; v = 1; ps = [string]$PSVersionTable.PSVersion }
        while ($true) {
          $line = [Console]::In.ReadLine()
          if ($null -eq $line) { exit 0 }
          $req = $null
          try { $req = $__oJs.DeserializeObject($__oUtf8.GetString([Convert]::FromBase64String($line))) } catch { $req = $null }
          if ($req -isnot [System.Collections.Generic.IDictionary[string, object]]) { __oSend @{ t = 'error'; code = 'bad_request' }; continue }
          $op = [string]$req['op']
          try {
            if ($op -eq 'parse') { __oSend @{ t = 'result'; ast = [string](ConvertTo-OptimusAst -Text ([string]$req['text'])) } }
            elseif ($op -eq 'describe') { __oDescribe $req }
            elseif ($op -eq 'run') { __oRun $req }
            elseif ($op -eq 'quit') { exit 0 }
            else { __oSend @{ t = 'error'; code = 'unknown_op' } }
          } catch {
            __oSend @{ t = 'error'; code = 'failed'; message = [string]$_.Exception.Message }
          }
        }
        """;
}
