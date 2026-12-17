namespace BTCPayServer.Plugins.ExchangePay.Tests.Support;

/// <summary>The files of the repository that are no source of a project: pages for people, pictures, scripts.</summary>
internal static class RepositoryFiles
{
    /// <summary>The repository's folder: the first one above the tests' output that holds the solution.</summary>
    public static string Root { get; } = Find();

    public static string PathOf(params string[] parts) => Path.Combine([Root, .. parts]);

    public static string Read(params string[] parts) => File.ReadAllText(PathOf(parts));

    private static string Find()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
        {
            if (File.Exists(Path.Combine(folder.FullName, "ExchangePay.slnx")))
                return folder.FullName;
        }
        throw new Xunit.Sdk.XunitException($"No folder above {AppContext.BaseDirectory} holds ExchangePay.slnx.");
    }
}
