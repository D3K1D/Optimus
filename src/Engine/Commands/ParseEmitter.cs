namespace OptimizationTool.Engine.Commands;

/// <summary>
/// The fixed Windows PowerShell 5.1 text that parses a command and emits its AST as JSON. It calls
/// <c>[System.Management.Automation.Language.Parser]::ParseInput</c> only: the text is never executed, nothing is looked
/// up or imported. The worker's bootstrap (and the helper's) defines it once with <see cref="Script"/> and calls
/// <c>ConvertTo-OptimusAst -Text $text</c>, which returns one line of JSON (ASCII only: every other character is a
/// <c>\uXXXX</c> escape). <see cref="PsAst.Read"/> reads it back strictly.
/// <para><b>Format (version 1).</b> Root:
/// <c>{"v":1, "statements":[stmt], "errors":[{"code","line","column"}], "requirements":bool, "usings":int,
/// "paramBlock":bool, "namedBlocks":bool, "traps":bool, "truncated":bool}</c>.
/// Every node is an object with a tag <c>t</c>:</para>
/// <list type="bullet">
/// <item>statements: <c>pipeline {elements:[element]}</c>; <c>assign {op, left, right}</c> (TokenKind of the operator;
/// left an expression, right a statement); <c>statement {kind, statements}</c> for every other statement type
/// (If/ForEach/For/While/DoWhile/DoUntil/Switch/Try/Trap/FunctionDefinition/Data/Break/Continue/Return/Exit/Throw/Block/
/// ConfigurationDefinition/DynamicKeywordStatement/TypeDefinition/Using/ErrorStatement, by AST type name).</item>
/// <item><b>Bodies</b> (<c>statements</c> of <c>statement</c> and <c>scriptBlock</c>, <c>children</c> of <c>unknown</c>):
/// every statement or expression under the node whose nearest statement-or-expression ancestor is the node itself, in
/// source order: conditions, loop variables, clause tests, bodies, catch and finally blocks, function and script-block
/// bodies (every named block), parameter defaults and attribute arguments. Nothing under such a node is left out.</item>
/// <item>pipeline elements: <c>command {op: "Unknown"|"Ampersand"|"Dot", name: expr, elements:[parameter|expr],
/// redirections:[…]}</c>; <c>expression {expr, redirections}</c>; <c>parameter {name, text, arg: expr|null}</c> (name
/// as written without the dash, text the source text, arg only for <c>-Name:value</c>).</item>
/// <item>redirections: <c>fileRedirection {from, append, location}</c> (location: the target expression); <c>mergeRedirection {from, to}</c> (RedirectionStream names).</item>
/// <item>expressions: <c>string {kind, value}</c> (StringConstantType: BareWord, SingleQuoted, DoubleQuoted,
/// SingleQuotedHereString, DoubleQuotedHereString); <c>expandable {kind, value, text, nested:[{start, end, expr}]}</c>
/// (offsets into text, which includes the quotes); <c>number {type, value, text}</c> (.NET type name, invariant value);
/// <c>array {items}</c>; <c>arrayExpr {statements}</c> (<c>@()</c>); <c>subExpr {statements}</c> (<c>$()</c>);
/// <c>paren {pipeline}</c>; <c>hashtable {pairs:[{key, value}]}</c>; <c>variable {path, drive, unscoped,
/// splatted}</c> (path = VariablePath.UserPath, drive = DriveName when drive-qualified else null);
/// <c>member {static, target, member}</c>; <c>invoke {static, target, member, args}</c>; <c>type {name}</c>
/// (TypeName.FullName as written); <c>convert {type, child}</c>; <c>scriptBlock {statements}</c>;
/// <c>binary {op, left, right}</c>; <c>unary {op, child}</c> (TokenKind names).</item>
/// <item><c>unknown {kind, children}</c>: any AST type not listed (IndexExpression, AttributedExpression,
/// UsingExpression, ErrorExpression, …) by type name. Without children: <c>depth</c> past 48 levels, <c>limit</c> past
/// 5000 nodes (then <c>truncated</c> is true), traps inside <c>@()</c>/<c>$()</c>. The classifier refuses every unknown
/// node, assignment, statement and script block whatever their bodies; the step guard (<see cref="StepGuard"/>) looks
/// inside them.</item>
/// <item>Added after part A's fixtures were captured, additively (older JSON reads with them absent): assign
/// <c>left</c>/<c>right</c>, <c>statements</c>, <c>children</c>, <c>location</c>.</item>
/// </list>
/// Types are matched by exact name, so a subclass the emitter does not know is unknown, never mistaken for its base.
/// </summary>
public static class ParseEmitter
{
    /// <summary>Defines <c>ConvertTo-OptimusAst</c>. Pure: parses, never executes.</summary>
    public const string Script = """
        function ConvertTo-OptimusAst {
          param([string]$Text)
          $st = @{ n = 0; cut = $false }
          $inv = [System.Globalization.CultureInfo]::InvariantCulture
          function __oaQ($s) {
            if ($null -eq $s) { return 'null' }
            $e = [regex]::Replace([string]$s, '[^\x20\x21\x23-\x5B\x5D-\x7E]', { param($m) '\u{0:x4}' -f [int][char]$m.Value })
            return '"' + $e + '"'
          }
          function __oaB($v) { if ($v) { return 'true' } else { return 'false' } }
          function __oaL($items, [int]$d) {
            $parts = New-Object System.Collections.Generic.List[string]
            if ($null -ne $items) { foreach ($i in $items) { $parts.Add((__oaN $i $d)) } }
            return '[' + ($parts -join ',') + ']'
          }
          function __oaK($n, [int]$d) {
            $kids = $n.FindAll({
                param($x)
                if ($x -isnot [System.Management.Automation.Language.StatementAst] -and $x -isnot [System.Management.Automation.Language.ExpressionAst]) { return $false }
                $p = $x.Parent
                while ($null -ne $p -and $p -isnot [System.Management.Automation.Language.StatementAst] -and $p -isnot [System.Management.Automation.Language.ExpressionAst]) { $p = $p.Parent }
                return [object]::ReferenceEquals($p, $n)
              }, $true)
            return __oaL $kids $d
          }
          function __oaN($n, [int]$d) {
            if ($null -eq $n) { return 'null' }
            $st.n = $st.n + 1
            if ($st.n -gt 5000) { $st.cut = $true; return '{"t":"unknown","kind":"limit"}' }
            if ($d -gt 48) { return '{"t":"unknown","kind":"depth"}' }
            $k = $n.GetType().Name
            $d1 = $d + 1
            switch -exact ($k) {
              'PipelineAst' { return '{"t":"pipeline","elements":' + (__oaL $n.PipelineElements $d1) + '}' }
              'AssignmentStatementAst' { return '{"t":"assign","op":' + (__oaQ ([string]$n.Operator)) + ',"left":' + (__oaN $n.Left $d1) + ',"right":' + (__oaN $n.Right $d1) + '}' }
              'CommandAst' {
                $els = $n.CommandElements
                $name = __oaN $els[0] $d1
                $rest = New-Object System.Collections.Generic.List[string]
                for ($i = 1; $i -lt $els.Count; $i++) { $rest.Add((__oaN $els[$i] $d1)) }
                return '{"t":"command","op":' + (__oaQ ([string]$n.InvocationOperator)) + ',"name":' + $name + ',"elements":[' + ($rest -join ',') + '],"redirections":' + (__oaL $n.Redirections $d1) + '}'
              }
              'CommandExpressionAst' { return '{"t":"expression","expr":' + (__oaN $n.Expression $d1) + ',"redirections":' + (__oaL $n.Redirections $d1) + '}' }
              'CommandParameterAst' { return '{"t":"parameter","name":' + (__oaQ $n.ParameterName) + ',"text":' + (__oaQ $n.Extent.Text) + ',"arg":' + (__oaN $n.Argument $d1) + '}' }
              'FileRedirectionAst' { return '{"t":"fileRedirection","from":' + (__oaQ ([string]$n.FromStream)) + ',"append":' + (__oaB $n.Append) + ',"location":' + (__oaN $n.Location $d1) + '}' }
              'MergingRedirectionAst' { return '{"t":"mergeRedirection","from":' + (__oaQ ([string]$n.FromStream)) + ',"to":' + (__oaQ ([string]$n.ToStream)) + '}' }
              'StringConstantExpressionAst' { return '{"t":"string","kind":' + (__oaQ ([string]$n.StringConstantType)) + ',"value":' + (__oaQ $n.Value) + '}' }
              'ExpandableStringExpressionAst' {
                $base = $n.Extent.StartOffset
                $nested = New-Object System.Collections.Generic.List[string]
                if ($null -ne $n.NestedExpressions) {
                  foreach ($x in $n.NestedExpressions) {
                    $nested.Add('{"start":' + ($x.Extent.StartOffset - $base) + ',"end":' + ($x.Extent.EndOffset - $base) + ',"expr":' + (__oaN $x $d1) + '}')
                  }
                }
                return '{"t":"expandable","kind":' + (__oaQ ([string]$n.StringConstantType)) + ',"value":' + (__oaQ $n.Value) + ',"text":' + (__oaQ $n.Extent.Text) + ',"nested":[' + ($nested -join ',') + ']}'
              }
              'ConstantExpressionAst' {
                $v = $n.Value
                if ($null -eq $v) { $ty = 'Null'; $s = '' }
                else {
                  $ty = $v.GetType().Name
                  if ($v -is [double]) { $s = $v.ToString('R', $inv) }
                  elseif ($v -is [System.IFormattable]) { $s = $v.ToString($null, $inv) }
                  else { $s = [string]$v }
                }
                return '{"t":"number","type":' + (__oaQ $ty) + ',"value":' + (__oaQ $s) + ',"text":' + (__oaQ $n.Extent.Text) + '}'
              }
              'ArrayLiteralAst' { return '{"t":"array","items":' + (__oaL $n.Elements $d1) + '}' }
              'ArrayExpressionAst' {
                $b = $n.SubExpression
                if ($null -ne $b.Traps -and $b.Traps.Count -gt 0) { return '{"t":"unknown","kind":"Traps"}' }
                return '{"t":"arrayExpr","statements":' + (__oaL $b.Statements $d1) + '}'
              }
              'SubExpressionAst' {
                $b = $n.SubExpression
                if ($null -ne $b.Traps -and $b.Traps.Count -gt 0) { return '{"t":"unknown","kind":"Traps"}' }
                return '{"t":"subExpr","statements":' + (__oaL $b.Statements $d1) + '}'
              }
              'ParenExpressionAst' { return '{"t":"paren","pipeline":' + (__oaN $n.Pipeline $d1) + '}' }
              'HashtableAst' {
                $pairs = New-Object System.Collections.Generic.List[string]
                foreach ($p in $n.KeyValuePairs) { $pairs.Add('{"key":' + (__oaN $p.Item1 $d1) + ',"value":' + (__oaN $p.Item2 $d1) + '}') }
                return '{"t":"hashtable","pairs":[' + ($pairs -join ',') + ']}'
              }
              'VariableExpressionAst' {
                $vp = $n.VariablePath
                $drive = 'null'
                if ($vp.IsDriveQualified) { $drive = __oaQ $vp.DriveName }
                return '{"t":"variable","path":' + (__oaQ $vp.UserPath) + ',"drive":' + $drive + ',"unscoped":' + (__oaB $vp.IsUnscopedVariable) + ',"splatted":' + (__oaB $n.Splatted) + '}'
              }
              'MemberExpressionAst' { return '{"t":"member","static":' + (__oaB $n.Static) + ',"target":' + (__oaN $n.Expression $d1) + ',"member":' + (__oaN $n.Member $d1) + '}' }
              'InvokeMemberExpressionAst' { return '{"t":"invoke","static":' + (__oaB $n.Static) + ',"target":' + (__oaN $n.Expression $d1) + ',"member":' + (__oaN $n.Member $d1) + ',"args":' + (__oaL $n.Arguments $d1) + '}' }
              'TypeExpressionAst' { return '{"t":"type","name":' + (__oaQ $n.TypeName.FullName) + '}' }
              'ConvertExpressionAst' { return '{"t":"convert","type":' + (__oaQ $n.Type.TypeName.FullName) + ',"child":' + (__oaN $n.Child $d1) + '}' }
              'ScriptBlockExpressionAst' { return '{"t":"scriptBlock","statements":' + (__oaK $n $d1) + '}' }
              'BinaryExpressionAst' { return '{"t":"binary","op":' + (__oaQ ([string]$n.Operator)) + ',"left":' + (__oaN $n.Left $d1) + ',"right":' + (__oaN $n.Right $d1) + '}' }
              'UnaryExpressionAst' { return '{"t":"unary","op":' + (__oaQ ([string]$n.TokenKind)) + ',"child":' + (__oaN $n.Child $d1) + '}' }
              { $_ -in 'IfStatementAst', 'ForEachStatementAst', 'ForStatementAst', 'WhileStatementAst', 'DoWhileStatementAst', 'DoUntilStatementAst',
                'SwitchStatementAst', 'TryStatementAst', 'TrapStatementAst', 'FunctionDefinitionAst', 'DataStatementAst', 'BreakStatementAst',
                'ContinueStatementAst', 'ReturnStatementAst', 'ExitStatementAst', 'ThrowStatementAst', 'BlockStatementAst',
                'ConfigurationDefinitionAst', 'DynamicKeywordStatementAst', 'TypeDefinitionAst', 'UsingStatementAst', 'ErrorStatementAst' } {
                return '{"t":"statement","kind":' + (__oaQ $k) + ',"statements":' + (__oaK $n $d1) + '}'
              }
              default { return '{"t":"unknown","kind":' + (__oaQ $k) + ',"children":' + (__oaK $n $d1) + '}' }
            }
          }
          $tokens = $null
          $errors = $null
          $ast = [System.Management.Automation.Language.Parser]::ParseInput($Text, [ref]$tokens, [ref]$errors)
          $eb = $ast.EndBlock
          $stmts = '[]'
          $traps = $false
          if ($null -ne $eb) {
            $stmts = __oaL $eb.Statements 0
            $traps = ($null -ne $eb.Traps -and $eb.Traps.Count -gt 0)
          }
          $named = ($null -ne $ast.BeginBlock) -or ($null -ne $ast.ProcessBlock) -or ($null -ne $ast.DynamicParamBlock) -or ($null -ne $eb -and -not $eb.Unnamed)
          $usings = 0
          if ($null -ne $ast.UsingStatements) { $usings = $ast.UsingStatements.Count }
          $errs = New-Object System.Collections.Generic.List[string]
          if ($null -ne $errors) {
            foreach ($e in $errors) { $errs.Add('{"code":' + (__oaQ $e.ErrorId) + ',"line":' + $e.Extent.StartLineNumber + ',"column":' + $e.Extent.StartColumnNumber + '}') }
          }
          return '{"v":1,"statements":' + $stmts + ',"errors":[' + ($errs -join ',') + '],"requirements":' + (__oaB ($null -ne $ast.ScriptRequirements)) + ',"usings":' + $usings + ',"paramBlock":' + (__oaB ($null -ne $ast.ParamBlock)) + ',"namedBlocks":' + (__oaB $named) + ',"traps":' + (__oaB $traps) + ',"truncated":' + (__oaB $st.cut) + '}'
        }
        """;
}
