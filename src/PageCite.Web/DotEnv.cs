using Microsoft.Extensions.Configuration.EnvironmentVariables;

namespace PageCite.Web;

/// <summary>
/// Loads <c>.env.local</c> and <c>.env</c> (as written by <c>neon deploy</c> and similar tools) into configuration.
/// These per-user files override <c>appsettings.json</c>; real environment variables and the command line
/// override them.
/// </summary>
public static class DotEnv
{
    /// <summary>Adds dotenv values from the first matching files found in <paramref name="startDirectory"/> or its parents.</summary>
    public static IConfigurationBuilder AddDotEnvFiles(this IConfigurationBuilder configuration, string? startDirectory = null)
    {
        var values = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);

        // .env first, then .env.local so local values override.
        foreach (var name in new[] { ".env", ".env.local" })
        {
            if (Find(startDirectory ?? Directory.GetCurrentDirectory(), name) is { } path)
            {
                foreach (var (key, value) in Parse(File.ReadAllLines(path)))
                {
                    values[key] = value;
                }
            }
        }

        if (values.Count > 0)
        {
            // Above appsettings, below environment variables: insert just before the unprefixed
            // environment variable source (the host adds prefixed DOTNET_/ASPNETCORE_ ones earlier).
            var source = new ConfigurationBuilder().AddInMemoryCollection(values).Sources[0];
            var index = -1;
            for (var i = configuration.Sources.Count - 1; i >= 0; i--)
            {
                if (configuration.Sources[i] is EnvironmentVariablesConfigurationSource { Prefix: null or "" })
                {
                    index = i;
                    break;
                }
            }

            if (index >= 0)
            {
                configuration.Sources.Insert(index, source);
            }
            else
            {
                configuration.Sources.Add(source);
            }
        }

        return configuration;
    }

    /// <summary>Parses <c>KEY=VALUE</c> lines; ignores comments, blank lines and an <c>export</c> prefix; strips matching quotes.</summary>
    public static IEnumerable<(string Key, string Value)> Parse(IEnumerable<string> lines)
    {
        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
            {
                continue;
            }

            if (line.StartsWith("export ", StringComparison.Ordinal))
            {
                line = line[7..].TrimStart();
            }

            var eq = line.IndexOf('=', StringComparison.Ordinal);
            if (eq <= 0)
            {
                continue;
            }

            var key = line[..eq].Trim();
            var value = line[(eq + 1)..].Trim();
            if (value.Length >= 2 && (value[0] == '"' || value[0] == '\'') && value[^1] == value[0])
            {
                value = value[1..^1];
            }

            // Map __ to : like environment variables do, so PageCite__Store works here too.
            yield return (key.Replace("__", ":", StringComparison.Ordinal), value);
        }
    }

    private static string? Find(string directory, string name)
    {
        for (var dir = new DirectoryInfo(directory); dir is not null; dir = dir.Parent)
        {
            var path = Path.Combine(dir.FullName, name);
            if (File.Exists(path))
            {
                return path;
            }
        }

        return null;
    }
}
