using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;

namespace Sociallis.Totem.Api.Tests;

public sealed class TotemApiFactory : WebApplicationFactory<Program>
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), $"sociallis-totem-test-{Guid.NewGuid():N}");

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Development");
        builder.UseSetting("DevelopmentDemo:Enabled", "true");
        builder.UseSetting("Database:Path", Path.Combine(directory, "totem.db"));
        builder.UseSetting("Access:Keys:second:Token", "test-second-terminal-sociallis-token");
        builder.UseSetting("Access:Keys:second:Role", "terminal");
        builder.UseSetting("Access:Keys:second:TerminalId", "second");
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing && Directory.Exists(directory))
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(directory, recursive: true);
        }
    }
}
