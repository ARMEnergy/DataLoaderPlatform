using System.Globalization;
using System.IO.Compression;
using Xunit;

namespace DataLoader.Eurostat.Tests;

/// <summary>
/// Design §12: "the nrg_cb_pem JSON-vs-CSV round trip from the API probe artefacts". The same release
/// (UPDATE_DATA 2026-12-11T11:00+0100) was saved as JSON-stat and as SDMX-CSV (scratchpad\probes\Eurostat,
/// 2026-12-16). SDMX-CSV states every key, value and flag explicitly, one row per cell, so it is an
/// independent oracle for the JSON-stat decode: every row the reader stages must equal a CSV row, and
/// vice versa, including the 290 confidential status-only cells.
/// </summary>
public class EurostatRoundTripTests
{
    private static byte[] Gunzip(string fixture)
    {
        using var input = new GZipStream(new MemoryStream(TestSupport.Fixture(fixture)), CompressionMode.Decompress);
        using var output = new MemoryStream();
        input.CopyTo(output);
        return output.ToArray();
    }

    private static string Render(string freq, string siec, string unit, string geo, DateTime period, decimal? value, string? flag, string? conf) =>
        string.Join("|", freq, siec, unit, geo, period.ToString("yyyy-MM", CultureInfo.InvariantCulture),
            value?.ToString(CultureInfo.InvariantCulture) ?? "NULL", flag ?? "NULL", conf ?? "NULL");

    [Fact]
    public async Task The_nrg_cb_pem_json_decode_equals_the_sdmx_csv_of_the_same_release_cell_for_cell()
    {
        // ---- the oracle: SDMX-CSV ---------------------------------------------------------------------
        var csv = new List<string>();
        using (var reader = new StreamReader(new MemoryStream(Gunzip("roundtrip/full_nrg_cb_pem.sdmxcsv.gz"))))
        {
            Assert.Equal("DATAFLOW,LAST UPDATE,freq,siec,unit,geo,TIME_PERIOD,OBS_VALUE,OBS_FLAG,CONF_STATUS", reader.ReadLine());
            string? line;
            while ((line = reader.ReadLine()) is not null)
            {
                var f = line.Split(',');
                Assert.Equal(10, f.Length);
                Assert.Equal("11/12/26 11:00:00", f[1]);   // LAST UPDATE = UPDATE_DATA (dd/MM/yy, Luxembourg time)
                Assert.True(EurostatTime.TryParsePeriod(f[6], out var period), f[6]);
                csv.Add(Render(f[2], f[3], f[4], f[5], period,
                    f[7].Length == 0 ? null : decimal.Parse(f[7], NumberStyles.Number, CultureInfo.InvariantCulture),
                    f[8].Length == 0 ? null : f[8],
                    f[9].Length == 0 ? null : f[9]));
            }
        }

        // ---- the loader: the real reader over the JSON-stat body, against the real dataflow probe -------
        var probe = EurostatDataflowParser.Parse("nrg_cb_pem", TestSupport.Fixture("dataflow/nrg_cb_pem.xml"));
        var json = Gunzip("roundtrip/full_nrg_cb_pem.json.gz");
        var rig = ReaderRig.Empty(EurostatDescriptors.CbPem, probe);
        rig.Http.Route(rig.DataUrl, () => R.Bytes(200, json));

        var outcome = await rig.ReadAsync();

        Assert.Equal(213_137, outcome.ValuedRows);       // = OBS_COUNT (dataflow and payload)
        Assert.Equal(290, outcome.StatusOnlyRows);       // API §10.6
        var staged = rig.Rows.Select(r => Render((string)r[0]!, (string)r[1]!, (string)r[2]!, (string)r[3]!, (DateTime)r[4]!,
            (decimal?)r[5], (string?)r[6], (string?)r[7])).ToList();

        Assert.Equal(csv.Count, staged.Count);
        Assert.Equal(staged.Count, staged.Distinct(StringComparer.Ordinal).Count());   // one row per natural key

        var missingFromLoader = csv.Except(staged, StringComparer.Ordinal).Take(5).ToList();
        var notInCsv = staged.Except(csv, StringComparer.Ordinal).Take(5).ToList();
        Assert.True(missingFromLoader.Count == 0 && notInCsv.Count == 0,
            $"CSV rows the loader did not stage: [{string.Join("; ", missingFromLoader)}]; staged rows not in the CSV: [{string.Join("; ", notInCsv)}]");

        // Values keep the vendor's fixed decimals: "0.000" stays scale 3, never re-rendered through double.
        Assert.Contains(rig.Rows, r => r[5] is decimal d && d == 0m && d.Scale == 3);
        Assert.Equal(1, rig.Writer.Session.ApplyCalls);
        Assert.Equal(213_137, rig.Writer.Session.Parameter("@ExpectedValues"));
    }
}
