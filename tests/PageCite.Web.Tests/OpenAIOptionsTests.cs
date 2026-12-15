using Microsoft.Extensions.Configuration;

namespace PageCite.Web.Tests;

public class OpenAIOptionsTests
{
    private static IConfiguration Config(params (string Key, string? Value)[] values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values.Select(v => KeyValuePair.Create(v.Key, v.Value))).Build();

    [Test]
    public void Key_falls_back_to_OPENAI_API_KEY()
    {
        var options = Composition.OpenAIOptions(Config(("OPENAI_API_KEY", "sk-test")));

        options.ApiKey.ShouldBe("sk-test");
        options.ChatModel.ShouldBe("gpt-4.1-mini");
        options.EmbeddingModel.ShouldBe("text-embedding-3-small");
    }

    [Test]
    public void Explicit_key_wins()
    {
        var options = Composition.OpenAIOptions(Config(
            ("PageCite:OpenAI:ApiKey", "sk-explicit"),
            ("OPENAI_API_KEY", "sk-env")));

        options.ApiKey.ShouldBe("sk-explicit");
    }
}

public class DotEnvTests
{
    [Test]
    public void Env_files_override_appsettings_but_not_environment_variables()
    {
        var dir = Directory.CreateTempSubdirectory("pagecite-dotenv-");
        try
        {
            File.WriteAllText(Path.Combine(dir.FullName, ".env"), "PageCite__TopK=7\nPageCite__Mode=Dense\n");
            File.WriteAllText(Path.Combine(dir.FullName, ".env.local"), "PageCite__Mode=Keyword\nPageCite__ChunkSize=123\n");
            Environment.SetEnvironmentVariable("PageCite__ChunkSize", "999");

            var config = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["PageCite:TopK"] = "6", ["PageCite:Rerank"] = "false" }) // stands in for appsettings.json
                .AddEnvironmentVariables()
                .AddDotEnvFiles(dir.FullName)
                .Build();

            config["PageCite:TopK"].ShouldBe("7");          // .env beats appsettings
            config["PageCite:Mode"].ShouldBe("Keyword");    // .env.local beats .env
            config["PageCite:Rerank"].ShouldBe("false");    // untouched default stays
            config["PageCite:ChunkSize"].ShouldBe("999");   // real environment beats .env.local
        }
        finally
        {
            Environment.SetEnvironmentVariable("PageCite__ChunkSize", null);
            dir.Delete(recursive: true);
        }
    }
}
