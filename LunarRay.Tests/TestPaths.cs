namespace LunarRay.Tests;

internal static class TestPaths
{
    public static string FindAssetsPath()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null)
        {
            var packageAssets = Path.Combine(current.FullName, "package", "Assets");
            if (Directory.Exists(packageAssets))
                return packageAssets;

            var assets = Path.Combine(current.FullName, "Assets");
            if (Directory.Exists(assets))
                return assets;

            current = current.Parent;
        }

        throw new DirectoryNotFoundException("Unable to locate Assets directory for validation tests.");
    }

    public static string FindScriptsPath()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null)
        {
            var packageScripts = Path.Combine(current.FullName, "package", "Scripts");
            if (Directory.Exists(packageScripts))
                return packageScripts;

            var scripts = Path.Combine(current.FullName, "Scripts");
            if (Directory.Exists(scripts))
                return scripts;

            current = current.Parent;
        }

        throw new DirectoryNotFoundException("Unable to locate Scripts directory for validation tests.");
    }
}
