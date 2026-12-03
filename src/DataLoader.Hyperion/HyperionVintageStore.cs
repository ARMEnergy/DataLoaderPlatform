using Microsoft.Data.SqlClient;

namespace DataLoader.Hyperion;

/// <summary>
/// How many rows of one ShortTermForecast vintage for one forecast month arm already holds —
/// the check that lets the daily unit stop after page 1 once a vintage is complete
/// (docs/design/Hyperion.md §4). A read; never writes.
/// </summary>
internal interface IHyperionVintageStore
{
    Task<long> CountAsync(DateTime forecastMonth, DateTime vintage, CancellationToken ct);
}

internal sealed class SqlHyperionVintageStore : IHyperionVintageStore
{
    private readonly string _connectionString;

    public SqlHyperionVintageStore(string connectionString) => _connectionString = connectionString;

    public async Task<long> CountAsync(DateTime forecastMonth, DateTime vintage, CancellationToken ct)
    {
        await using var conn = new SqlConnection(_connectionString);
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = new SqlCommand(
            // A range seek: the clustered key is (Forecast_Run_Date, date, api).
            "SELECT COUNT_BIG(*) FROM arm.ShortTermForecast WHERE Forecast_Run_Date = @v AND [date] = @m;", conn)
        {
            CommandTimeout = 120
        };
        cmd.Parameters.Add("@v", System.Data.SqlDbType.Date).Value = vintage.Date;
        cmd.Parameters.Add("@m", System.Data.SqlDbType.Date).Value = forecastMonth.Date;
        var result = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return result is long n ? n : 0;
    }
}
