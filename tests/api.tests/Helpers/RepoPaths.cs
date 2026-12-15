namespace ApiTests.Helpers;

/// <summary>Locates files in the repository from the test output folder.</summary>
internal static class RepoPaths
{
    public static string Root()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "PersonalSite.slnx")))
                return dir.FullName;
        throw new InvalidOperationException("Could not find the repository root (PersonalSite.slnx).");
    }

    public static string Combine(params string[] relative) => Path.Combine([Root(), .. relative]);
}
