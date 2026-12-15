namespace PageCite.UnitTests.Application;

public class PostgresConnectionStringTests
{
    [Test]
    public void Converts_neon_style_url()
    {
        var cs = PageCite.Infrastructure.Postgres.PostgresConnectionString.Normalize(
            "postgresql://app_user:p%40ss@ep-x-pooler.eu-central-1.aws.neon.tech/neondb?sslmode=require&channel_binding=require");

        var b = new Npgsql.NpgsqlConnectionStringBuilder(cs);
        b.Host.ShouldBe("ep-x-pooler.eu-central-1.aws.neon.tech");
        b.Port.ShouldBe(5432);
        b.Database.ShouldBe("neondb");
        b.Username.ShouldBe("app_user");
        b.Password.ShouldBe("p@ss");
        b.SslMode.ShouldBe(Npgsql.SslMode.Require);
        b.ChannelBinding.ShouldBe(Npgsql.ChannelBinding.Require);
    }

    [Test]
    public void Leaves_keyword_strings_alone()
    {
        const string cs = "Host=localhost;Database=rag;Username=rag;Password=rag";
        PageCite.Infrastructure.Postgres.PostgresConnectionString.Normalize(cs).ShouldBe(cs);
    }
}
