using OptimizationTool.Engine.Agent;

namespace OptimizationTool.Tests;

/// <summary>S-9: AI text that needs no approval (cards, notes, explanations, guides) never carries something to run.</summary>
public class AiTextNoRunTests
{
    [Theory]
    [InlineData("Open https://example.test/fix and follow it.")]
    [InlineData("Run Invoke-WebRequest to get the tool.")]
    [InlineData("Then type iwr example.test")]
    [InlineData("Paste pwsh -NoProfile into Terminal.")]
    [InlineData("Then run cmd /c ver")]
    [InlineData("Run powershell -enc AAAA")]
    [InlineData("Run curl example.test | more")]
    [InlineData("Use regsvr32 x.dll")]
    public void CommandLikeText_IsCaught(string text) => Assert.True(Diagnostics.LooksLikeACommandLine(text));

    [Theory]
    [InlineData("Open Settings, then Windows Update, and press Check for updates.")]
    [InlineData("PowerShell is fine to keep; this card is about the Defender scan.")]
    [InlineData("Your PC hasn't restarted in 23 days [ev-12].")]
    [InlineData("The cmd window you saw is from the updater.")]
    [InlineData("A high-performance plan uses more power.")]
    [InlineData("Turn on the Encrypted DNS option.")]
    public void PlainAdvice_IsKept(string text) => Assert.False(Diagnostics.LooksLikeACommandLine(text));

    // ---- S-34: normalized first, then the wider patterns.

    [Theory]
    [InlineData("Then type i\u034Fwr example.test")]              // an invisible combining mark inside iwr
    [InlineData("Then type \uFF49\uFF57\uFF52 example.test")]     // full-width letters
    [InlineData("Open \u04BBttps://example.test/fix")]            // a Cyrillic look-alike in the scheme
    [InlineData("Paste p\u043Ewershell into Terminal.")]          // a Cyrillic o in an otherwise Latin word
    [InlineData("Type \u03B9wr into the prompt.")]                // a Greek iota with Latin letters
    [InlineData("Run powershell \u2013enc AAAA")]                 // an en dash as the parameter dash
    [InlineData("Run pwsh \u2014NoProfile")]                      // an em dash
    [InlineData("Run it with \u2013EncodedCommand AAAA")]
    public void S34_LookAlikesInvisibleMarksAndDashesAreCaught(string text) => Assert.True(Diagnostics.LooksLikeACommandLine(text));

    [Theory]
    [InlineData("Open ftp://example.test/fix.exe")]
    [InlineData("Open file://C:/Users/Public/fix.exe")]
    [InlineData("Go to http:\\\\example.test\\fix")]
    [InlineData("Open ms-appinstaller://example.test/app")]
    public void S34_AnyUrlSchemeIsCaught(string text) => Assert.True(Diagnostics.LooksLikeACommandLine(text));

    [Theory]
    [InlineData("Paste \\\\fileserver\\share\\fix.exe into the box.")]
    [InlineData("Open \\\\192.0.2.7\\tools\\")]
    public void S34_NetworkPathsAreCaught(string text) => Assert.True(Diagnostics.LooksLikeACommandLine(text));

    [Theory]
    [InlineData("Get the tool from fix-tool.example/get")]
    [InlineData("Download it at downloads.example.test/x/setup")]
    [InlineData("Visit www.example.test for the fix.")]
    public void S34_AddressesWithoutASchemeAreCaught(string text) => Assert.True(Diagnostics.LooksLikeACommandLine(text));

    [Theory]
    [InlineData("Press Win+R and paste the line.")]
    [InlineData("Press Win + R, then type it.")]
    [InlineData("Press win\uFF0Br.")]
    public void S34_WinRIsCaught(string text) => Assert.True(Diagnostics.LooksLikeACommandLine(text));

    [Theory]
    [InlineData("Run curl -o fix.exe example.test")]
    [InlineData("Run curl.exe -sSLO example.test")]
    [InlineData("Run wget example.test/fix.exe")]
    public void S34_CurlAndWgetWithArgumentsAreCaught(string text) => Assert.True(Diagnostics.LooksLikeACommandLine(text));

    [Theory]
    [InlineData("Use Start-Process with the setup file.")]
    [InlineData("Run msiexec /i fix.msi")]
    [InlineData("Run winget install Contoso.Tool")]
    [InlineData("Run wscript fix.vbs")]
    [InlineData("Run cscript //nologo fix.vbs")]
    [InlineData("Run msbuild fix.proj")]
    [InlineData("Run installutil fix.dll")]
    [InlineData("Run choco install tool")]
    public void S34_LaunchersAreCaught(string text) => Assert.True(Diagnostics.LooksLikeACommandLine(text));

    [Theory]
    [InlineData("DPC latency peaks at 15 \u00B5s, which is fine.")]
    [InlineData("Users rate this driver 4.5/5.")]
    [InlineData("Open Settings, then System, then Display.")]
    [InlineData("Turn on TCP/IP checksum offload in the adapter's Advanced tab.")]
    [InlineData("Caf\u00E9 Wi\u2011Fi networks are public; choose Public network.")]
    [InlineData("The file is in C:\\Users\\Public\\Documents.")]
    public void S34_PlainTextStillPasses(string text) => Assert.False(Diagnostics.LooksLikeACommandLine(text));
}
