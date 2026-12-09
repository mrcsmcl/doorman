namespace Doorman.Updates.Tests;

public sealed class UpdatePolicyTests
{
    private const string Local = @"C:\Users\ana\AppData\Local";
    private const string Installed = @"C:\Users\ana\AppData\Local\Programs\Doorman\Doorman.exe";

    [Fact]
    public void Release_build_in_the_install_folder_is_eligible()
    {
        var result = UpdatePolicy.Evaluate("owner/repo", Installed, Local);

        Assert.True(result.IsEligible);
        Assert.Equal("owner/repo", result.Repository);
        Assert.Equal(Installed, result.ExePath);
    }

    [Theory]
    [InlineData(@"c:\users\ANA\appdata\local\programs\doorman\DOORMAN.EXE")]
    [InlineData(@"C:\Users\ana\AppData\Local\Programs\Doorman\..\Doorman\Doorman.exe")]
    [InlineData(@"C:/Users/ana/AppData/Local/Programs/Doorman/Doorman.exe")]
    public void Path_comparison_is_normalized_and_case_insensitive(string exe) =>
        Assert.True(UpdatePolicy.Evaluate("owner/repo", exe, Local + @"\").IsEligible);

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Local_build_without_repository_is_disabled(string? repository)
    {
        var result = UpdatePolicy.Evaluate(repository, Installed, Local);

        Assert.False(result.IsEligible);
        Assert.Equal(UpdateDisabledReason.NoRepository, result.Reason);
    }

    [Theory]
    [InlineData(@"C:\Users\ana\Desktop\Doorman App\Doorman.exe")]
    [InlineData(@"C:\Users\ana\AppData\Local\Programs\Doorman2\Doorman.exe")]
    [InlineData(@"C:\Users\ana\AppData\Local\Programs\Doorman\sub\Doorman.exe")]
    [InlineData(@"C:\Users\bob\AppData\Local\Programs\Doorman\Doorman.exe")]
    [InlineData(@"D:\Doorman\Doorman.exe")]
    [InlineData("")]
    [InlineData(null)]
    public void Copy_outside_the_install_folder_is_disabled(string? exe)
    {
        var result = UpdatePolicy.Evaluate("owner/repo", exe, Local);

        Assert.False(result.IsEligible);
        Assert.Equal(UpdateDisabledReason.NotInstalled, result.Reason);
    }

    [Fact]
    public void Missing_local_app_data_is_disabled() =>
        Assert.False(UpdatePolicy.Evaluate("owner/repo", Installed, null).IsEligible);

    [Fact]
    public void This_test_assembly_has_no_repository_so_the_running_process_is_disabled() =>
        Assert.False(UpdatePolicy.ForCurrentProcess(typeof(UpdatePolicyTests).Assembly).IsEligible);
}
