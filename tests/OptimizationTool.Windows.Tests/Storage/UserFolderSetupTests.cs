using OptimizationTool.Windows.Storage;

namespace OptimizationTool.Windows.Tests.Storage;

/// <summary>
/// m9 §20.7, second-delivery answers E3-2 and E3-5: the temporary folder is worked out in the host from the user's own local
/// app data folder, and cloud placeholders are made visible at start-up with any refusal ignored. Pure logic and fakes only:
/// no test reads the real temporary folder or changes its own process's placeholder mode.
/// </summary>
public class UserFolderSetupTests
{
    private const string Local = @"C:\Users\u\AppData\Local";

    [Theory]
    [InlineData(@"C:\Users\u\AppData\Local\Temp\", @"C:\Users\u\AppData\Local\Temp")]   // the usual answer, kept
    [InlineData(@"C:\Users\u\AppData\Local\Temp\2\", @"C:\Users\u\AppData\Local\Temp\2")] // a per-session folder inside it
    [InlineData(@"C:\", Local + @"\Temp")]                                                 // a TMP handed down that points elsewhere
    [InlineData(@"C:\Users\u\Documents", Local + @"\Temp")]
    [InlineData(Local, Local + @"\Temp")]                                                  // the local app data folder itself
    [InlineData(@"C:\Users\u\AppData\LocalX\Temp", Local + @"\Temp")]                      // a look-alike prefix
    [InlineData(@"C:\Users\u\AppData\Local\Microsoft", Local + @"\Temp")]                  // §21 review D5: elsewhere in local app data
    [InlineData(@"C:\Users\u\AppData\Local\Programs\Tool", Local + @"\Temp")]
    [InlineData(@"C:\Users\u\AppData\Local\TempX", Local + @"\Temp")]                       // a look-alike of Temp
    [InlineData(@"C:\Users\u\AppData\Local\Temp\..\Packages", Local + @"\Temp")]            // climbs out of Temp
    [InlineData(@"\\server\share\temp", Local + @"\Temp")]
    [InlineData(@"temp", Local + @"\Temp")]
    [InlineData(null, Local + @"\Temp")]
    public void The_temporary_folder_is_trusted_only_inside_the_users_local_app_data(string? candidate, string expected) =>
        Assert.Equal(expected, UserTemp.Choose(candidate, Local));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(@"relative\Local")]
    public void Without_the_local_app_data_folder_there_is_no_temporary_place(string? local) =>
        Assert.Null(UserTemp.Choose(@"C:\Users\u\AppData\Local\Temp", local));

    [Fact]
    public void Placeholders_are_asked_to_be_exposed_and_a_refusal_is_ignored()
    {
        var asked = new List<sbyte>();
        Assert.True(PlaceholderMode.Expose(m => { asked.Add(m); return 1; }));   // the previous mode comes back
        Assert.Equal(new sbyte[] { PlaceholderMode.ExposePlaceholders }, asked);
        Assert.Equal((sbyte)2, PlaceholderMode.ExposePlaceholders);                    // PHCM_EXPOSE_PLACEHOLDERS
        Assert.False(PlaceholderMode.Expose(_ => -1));                          // PHCM_ERROR_INVALID_PARAMETER
        Assert.False(PlaceholderMode.Expose(_ => -2));                          // PHCM_ERROR_NO_TEB
        Assert.False(PlaceholderMode.Expose(_ => throw new EntryPointNotFoundException()));
    }
}
