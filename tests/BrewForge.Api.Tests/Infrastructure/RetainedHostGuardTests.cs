namespace BrewForge.Api.Tests.Infrastructure;

public sealed class RetainedHostGuardTests
{
    [Fact]
    public async Task Attaching_requires_explicit_isolated_browser_mode()
    {
        await using var factory = new BrewForgeApiFactory();
        Assert.Throws<InvalidOperationException>(() => factory.AttachRetainedBrowserDatabase("brewforge_test_" + new string('a',32), Path.GetTempPath()));
    }

    [Theory]
    [InlineData("brewforge")]
    [InlineData("postgres")]
    [InlineData("brewforge_test_invalid")]
    public async Task A_shared_or_arbitrary_database_name_cannot_be_attached(string database)
    {
        await using var factory = new BrewForgeApiFactory();
        factory.EnableBrowserHost(5115,5177);
        Assert.Throws<InvalidOperationException>(() => factory.AttachRetainedBrowserDatabase(database, Path.GetTempPath()));
    }

    [Fact]
    public async Task Retained_storage_cannot_escape_the_owned_temporary_directory()
    {
        await using var factory = new BrewForgeApiFactory();
        factory.EnableBrowserHost(5115,5177);
        Assert.Throws<InvalidOperationException>(() => factory.AttachRetainedBrowserDatabase("brewforge_test_" + new string('a',32), Path.GetPathRoot(Path.GetTempPath())!));
    }
}
