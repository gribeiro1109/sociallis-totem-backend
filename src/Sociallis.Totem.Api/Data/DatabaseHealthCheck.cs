using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Sociallis.Totem.Api.Data;

public sealed class DatabaseHealthCheck(TotemDatabase database) : IHealthCheck
{
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA user_version;";
        return Task.FromResult(Convert.ToInt64(command.ExecuteScalar()) == 1
            ? HealthCheckResult.Healthy()
            : HealthCheckResult.Unhealthy("Esquema do banco indisponível."));
    }
}
