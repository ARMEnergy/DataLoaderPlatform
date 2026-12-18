using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace DataLoader.FileDownloader.Tests;

/// <summary>
/// Pins the SHIPPED <c>Loaders:FileDownloader</c> section of appsettings.json — what goes
/// live with the release — and the SQL rules the scripts must keep.
/// </summary>
public sealed class ShippedConfigTests
{
    private static string RepoFile(params string[] parts) =>
        Path.Combine(new[] { Path.GetDirectoryName(RepoPaths.SqlDirectory)!, ".." }.Concat(parts).ToArray());

    private static FileDownloaderSettings Shipped()
    {
        var config = new ConfigurationBuilder()
            .AddJsonFile(Path.GetFullPath(RepoFile("src", "DataLoader.Host", "appsettings.json")), optional: false)
            .Build();
        var s = new FileDownloaderSettings();
        config.GetSection("Loaders:FileDownloader").Bind(s);
        return s;
    }

    [Fact]
    public void Lists_bind_without_class_defaults_being_appended()
    {
        var s = Shipped();
        Assert.Equal(new[] { "Link", "Sftp", "Ftp" }, s.EnabledModes);
        Assert.Equal(6, s.ListingSources.Count);
    }

    [Fact]
    public void Only_Wells_Fargo_and_Platts_PipelineFlows_ship_enabled()
    {
        // FTP (SPP, Argus) was disabled in the legacy app since 2026-07 and ships disabled
        // here (decision 2026-12-11).
        Assert.Equal(new[] { "Platts PipelineFlows", "WellsFargo" },
            Shipped().ListingSources.Where(x => x.Enabled).Select(x => x.Name).OrderBy(x => x));
    }

    [Fact]
    public void Wells_Fargo_keeps_the_legacy_twice_daily_cadence()
    {
        var wf = Shipped().ListingSources.Single(x => x.Name == "WellsFargo");
        Assert.Equal(new[] { 6, 18 }, wf.RunHoursCentral);
        Assert.Equal("WellsFargo", wf.Credential);
        Assert.Equal(10022, wf.Port);
    }

    [Theory]
    [InlineData("2005", false)]
    [InlineData("2013", false)]
    [InlineData("2014", true)]
    [InlineData("2026", true)]
    [InlineData("2099", true)]
    public void Platts_history_keeps_the_original_2014_floor(string year, bool walked)
    {
        // ⚠ A bare '*' found 108 month files of 200-500 MB (2005-2013) on 2026-12-11 that
        // the original never fetched.
        var platts = Shipped().ListingSources.Single(x => x.Name == "Platts PipelineFlows");
        Assert.Equal(walked, ListingSourceModes.Matches(platts.WildcardFilters[0], year));
    }

    [Fact]
    public void Every_source_names_a_known_credential_set_and_a_valid_mode()
    {
        foreach (var source in Shipped().ListingSources)
        {
            Assert.Contains(source.Credential, FileDownloaderCredentials.Known);
            ListingSourceModes.Parse(source.Mode);
        }
    }

    [Fact]
    public void Credentials_an_ENABLED_source_needs_are_SEE_DB_and_nothing_else_is_a_literal_secret()
    {
        var s = Shipped();
        Assert.Equal("SEE_DB", s.PlattsSftpUsername);
        Assert.Equal("SEE_DB", s.PlattsSftpPassword);
        Assert.Equal("SEE_DB", s.WellsFargoSftpUsername);
        Assert.Equal("SEE_DB", s.WellsFargoSftpPrivateKey);
        // Disabled sources' secrets stay empty: a SEE_DB with no core.Param row fails the
        // whole loader at startup.
        Assert.Equal(string.Empty, s.ArgusFtpPassword);
        Assert.Equal(string.Empty, s.SppFtpPassword);
    }

    [Fact]
    public void The_legacy_per_source_quirks_are_carried_over()
    {
        var s = Shipped();
        Assert.Equal("https://www.gasquest.com/", s.LinkSources["GasQuest Gulf South"].Headers["Referer"]);
        Assert.Contains("File not found", s.LinkSources["Vector PDF"].NotFoundBodyMarkers);
        Assert.Contains("Document Not Found", s.LinkSources["NW Natural Mist Inventory"].NotFoundBodyMarkers);
    }

    [Fact]
    public void The_work_unit_budget_covers_every_http_retry()
    {
        // (RetryCount + 1) x HttpTimeoutSeconds + backoff must fit in the unit, or the
        // unit is cancelled mid-retry (the EIA lesson).
        var s = Shipped();
        var backoffSeconds = Enumerable.Range(0, s.RetryCount).Sum(i => s.RetryDelayMs * Math.Pow(2, i)) / 1000.0;
        Assert.True((s.RetryCount + 1) * s.HttpTimeoutSeconds + backoffSeconds < s.WorkUnitTimeoutSeconds);
    }

    // ------------------------------------------------------------------ SQL rules

    private static IEnumerable<string> AllSqlFiles() => Directory.GetFiles(RepoPaths.SqlDirectory, "*.sql");

    [Fact]
    public void Every_script_STARTS_with_its_USE()
    {
        foreach (var path in AllSqlFiles())
        {
            var lines = File.ReadAllLines(path);
            var expected = Path.GetFileName(path).StartsWith("004_") ? "USE [DataLoaderPlatform];" : "USE [Mako];";
            Assert.True(lines[0].TrimStart('﻿') == expected && lines[1].Trim() == "GO",
                $"{Path.GetFileName(path)}: line 1 must be '{expected}' and line 2 'GO'.");
        }
    }

    [Fact]
    public void The_drop_script_drops_exactly_the_five_objects_this_loader_owns()
    {
        var code = TvpParser.StripComments(File.ReadAllText(Path.Combine(RepoPaths.SqlDirectory, "999_DropFileDownloaderObjects.sql")));
        var dropped = Regex.Matches(code, @"\bDROP\s+(?:TABLE|TYPE|PROCEDURE)\s+(?<n>[\w\.]+)", RegexOptions.IgnoreCase)
            .Select(m => m.Groups["n"].Value).OrderBy(x => x);

        Assert.Equal(new[]
        {
            "download.FileDownloader_File",
            "download.FileDownloaderFileTvp",
            "download.usp_GetFileDownloaderQueue",
            "download.usp_MergeFileDownloaderFile",
            "download.usp_StampFileDownloaderRow"
        }, dropped);
    }

    [Fact]
    public void Secret_handling_scripts_never_return_a_value_column()
    {
        // 🔒 Result grids get saved and pasted into tickets.
        foreach (var name in new[] { "004_SeedFileDownloaderParams.sql", "005_MoveQuantumTokenToParam.sql" })
        {
            var code = TvpParser.StripComments(File.ReadAllText(Path.Combine(RepoPaths.SqlDirectory, name)));
            Assert.DoesNotMatch(new Regex(@"\bPRINT\b", RegexOptions.IgnoreCase), code);
            foreach (Match m in Regex.Matches(code, @"^SELECT\b(?<cols>.*?)\bFROM\b", RegexOptions.Multiline | RegexOptions.Singleline | RegexOptions.IgnoreCase))
            {
                // SELECT @var = ... assigns; it returns nothing to the client.
                if (m.Groups["cols"].Value.TrimStart().StartsWith('@')) continue;
                var cols = Regex.Replace(m.Groups["cols"].Value, @"N?'(?:[^']|'')*'", "''");   // literals are not columns
                Assert.DoesNotMatch(new Regex(@"(?<!LEN\()\[Value\]|\bToken\b|\bBaseURL\s*(,|$)", RegexOptions.IgnoreCase), cols);
            }
        }
    }
}
