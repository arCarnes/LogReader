namespace LogReader.Core.Tests;

using LogReader.Core;
using LogReader.Core.Models;
using LogReader.Infrastructure.Repositories;
using System.Collections.Immutable;
using System.Text.Json;

public class JsonSettingsRepositoryTests : IAsyncLifetime
{
    private string _testDir = null!;

    public Task InitializeAsync()
    {
        _testDir = Path.Combine(Path.GetTempPath(), "WeezTailSettingsTests_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_testDir);
        JsonStore.SetBasePathForTests(_testDir);
        return Task.CompletedTask;
    }

    public Task DisposeAsync()
    {
        JsonStore.SetBasePathForTests(null);
        if (Directory.Exists(_testDir))
            Directory.Delete(_testDir, true);
        return Task.CompletedTask;
    }

    [Fact]
    public async Task LoadAsync_NoFile_ReturnsDefaults()
    {
        var repo = new JsonSettingsRepository();

        var settings = await repo.LoadAsync();

        Assert.Null(settings.DefaultOpenDirectory);
        Assert.Equal("Consolas", settings.LogFontFamily);
        Assert.Equal(12, settings.DashboardFontSize);
        Assert.False(settings.IsDarkMode);
        Assert.Null(settings.Theme);
        Assert.Equal(AppTheme.Default, settings.GetEffectiveTheme());
        Assert.False(settings.ShowFullPathsInDashboard);
        Assert.True(settings.EnableSearchMatchHighlighting);
        Assert.Equal("#FFF59D", settings.SearchMatchHighlightColor);
        Assert.Empty(settings.HighlightRules);
        Assert.Empty(settings.ColorPickerCustomColors);
        Assert.Empty(settings.DateRollingPatterns);
    }

    [Fact]
    public async Task SaveLoad_RoundTrip_PersistsSettings()
    {
        var repo = new JsonSettingsRepository();
        var expected = new AppSettings
        {
            DefaultOpenDirectory = @"C:\logs",
            LogFontFamily = "Cascadia Mono",
            DashboardFontSize = 16,
            IsDarkMode = true,
            Theme = AppTheme.Dark,
            ShowFullPathsInDashboard = true,
            EnableSearchMatchHighlighting = false,
            SearchMatchHighlightColor = "#FFE082",
            ColorPickerCustomColors = new List<string>
            {
                "#FF4D4D",
                "#00AA66"
            },
            HighlightRules = new List<LineHighlightRule>
            {
                new()
                {
                    Pattern = "ERROR",
                    IsRegex = false,
                    CaseSensitive = false,
                    Color = "#FFCCCC",
                    IsEnabled = true
                }
            },
            DateRollingPatterns = new List<ReplacementPattern>
            {
                new()
                {
                    Name = "Log4Net",
                    FindPattern = @"\.log$",
                    IsRegex = true,
                    ReplacePattern = ".log{yyyyMMdd}"
                }
            }
        };

        await repo.SaveAsync(expected);
        var loaded = await repo.LoadAsync();

        Assert.Equal(expected.DefaultOpenDirectory, loaded.DefaultOpenDirectory);
        Assert.Equal(expected.LogFontFamily, loaded.LogFontFamily);
        Assert.Equal(16, loaded.DashboardFontSize);
        Assert.True(loaded.IsDarkMode);
        Assert.Equal(AppTheme.Dark, loaded.GetEffectiveTheme());
        Assert.Equal(expected.ShowFullPathsInDashboard, loaded.ShowFullPathsInDashboard);
        Assert.False(loaded.EnableSearchMatchHighlighting);
        Assert.Equal("#FFE082", loaded.SearchMatchHighlightColor);
        Assert.Equal(expected.ColorPickerCustomColors, loaded.ColorPickerCustomColors);
        Assert.Single(loaded.HighlightRules);
        Assert.Equal("ERROR", loaded.HighlightRules[0].Pattern);
        var savedPattern = Assert.Single(loaded.DateRollingPatterns);
        Assert.Equal("Log4Net", savedPattern.Name);
        Assert.True(savedPattern.IsRegex);
        Assert.Equal(".log{yyyyMMdd}", savedPattern.ReplacePattern);

        using var document = await JsonRepositoryAssertions.LoadPersistedDocumentAsync(_testDir, "settings.json");
        var data = JsonRepositoryAssertions.AssertVersionedEnvelope(document);
        Assert.Equal(@"C:\logs", data.GetProperty("defaultOpenDirectory").GetString());
        Assert.Equal(16, data.GetProperty("dashboardFontSize").GetInt32());
        Assert.True(data.GetProperty("isDarkMode").GetBoolean());
        Assert.Equal("Dark", data.GetProperty("theme").GetString());
        Assert.False(data.TryGetProperty("dashboardLoadConcurrency", out _));
        Assert.True(data.GetProperty("showFullPathsInDashboard").GetBoolean());
        Assert.False(data.GetProperty("enableSearchMatchHighlighting").GetBoolean());
        Assert.Equal("#FFE082", data.GetProperty("searchMatchHighlightColor").GetString());
        Assert.Equal(new[] { "#FF4D4D", "#00AA66" }, data.GetProperty("colorPickerCustomColors").EnumerateArray().Select(color => color.GetString()));
        Assert.Single(data.GetProperty("dateRollingPatterns").EnumerateArray());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ObsoleteLineNumberSetting_IsOmittedWhenSettingsAreSaved(bool import)
    {
        var repo = new JsonSettingsRepository();
        var path = JsonStore.GetFilePath("settings.json");
        await File.WriteAllTextAsync(path, """
            {
              "schemaVersion": 1,
              "data": { "logFontSize": 16, "showLineNumbers": false }
            }
            """);

        var settings = import ? await repo.LoadFromFileAsync(path) : await repo.LoadAsync();
        Assert.Equal(16, settings.LogFontSize);

        var savedPath = path;
        if (import)
        {
            savedPath = Path.Combine(_testDir, "settings-export.json");
            await repo.SaveToFileAsync(savedPath, settings);
        }
        else
        {
            await repo.SaveAsync(settings);
        }

        using var document = JsonDocument.Parse(await File.ReadAllTextAsync(savedPath));
        var data = JsonRepositoryAssertions.AssertVersionedEnvelope(document);
        Assert.Equal(16, data.GetProperty("logFontSize").GetInt32());
        Assert.False(data.TryGetProperty("showLineNumbers", out _));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LegacyDailyFilenameFormat_RetainsArchivePatternsOnLoadAndExport(bool import)
    {
        var repo = new JsonSettingsRepository();
        var path = JsonStore.GetFilePath("settings.json");
        await File.WriteAllTextAsync(path, """
            {
              "schemaVersion": 1,
              "data": {
                "dateRollingPatterns": [
                  {
                    "id": "regex", "name": "Daily and archive", "isRegex": true,
                    "findPattern": "(?:\\.(?<date>[0-9]{8}))?\\.log$", "replacePattern": ".{yyyyMMdd}.log",
                    "dailyFilenameDateFormat": "yyyyMMdd"
                  },
                  {
                    "id": "literal", "name": "Archive fallback",
                    "findPattern": "service.log.worker.log", "replacePattern": "service.log.worker.log.{yyyyMMdd}"
                  }
                ]
              }
            }
            """);

        var settings = import ? await repo.LoadFromFileAsync(path) : await repo.LoadAsync();
        var patterns = settings.DateRollingPatterns.Select(ConfiguredDatePathPattern.FromModel).ToImmutableArray();
        Assert.Equal(["regex", "literal"], patterns.Select(pattern => pattern.Id));
        Assert.True(patterns[0].IsRegex);
        var basePath = Path.Combine(_testDir, "service.log.worker.log");
        Assert.True(ConfiguredDatePathResolver.TryResolveCandidates(basePath, patterns, new(2026, 12, 3), 1,
            out var candidates, out _, out _));
        Assert.Equal<string>([Path.Combine(_testDir, "service.log.worker.20261202.log"), basePath + ".20261202"], candidates);

        var exportPath = Path.Combine(_testDir, "export.json");
        await repo.SaveToFileAsync(exportPath, settings);
        using var exported = JsonDocument.Parse(await File.ReadAllTextAsync(exportPath));
        var data = JsonRepositoryAssertions.AssertVersionedEnvelope(exported);
        var exportedPatterns = data.GetProperty("dateRollingPatterns");
        Assert.DoesNotContain(exportedPatterns.EnumerateArray(), pattern => pattern.TryGetProperty("dailyFilenameDateFormat", out _));
        Assert.Equal("Daily and archive", exportedPatterns[0].GetProperty("name").GetString());
        Assert.True(exportedPatterns[0].GetProperty("isRegex").GetBoolean());
    }

    [Theory]
    [InlineData(AppTheme.Default)]
    [InlineData(AppTheme.EasyReading)]
    [InlineData(AppTheme.Dark)]
    public async Task SaveLoad_Theme_RoundTrips(AppTheme theme)
    {
        var repo = new JsonSettingsRepository();
        await repo.SaveAsync(new AppSettings { Theme = theme, IsDarkMode = theme == AppTheme.Dark });

        var loaded = await repo.LoadAsync();

        Assert.Equal(theme, loaded.GetEffectiveTheme());
        Assert.Equal(theme == AppTheme.Dark, loaded.IsDarkMode);
        using var document = await JsonRepositoryAssertions.LoadPersistedDocumentAsync(_testDir, "settings.json");
        var data = JsonRepositoryAssertions.AssertVersionedEnvelope(document);
        Assert.Equal(theme.ToString(), data.GetProperty("theme").GetString());
    }

    [Theory]
    [InlineData(false, AppTheme.Default)]
    [InlineData(true, AppTheme.Dark)]
    public async Task LoadAsync_PreThemeSettings_UsesLegacyDarkFlag(bool isDarkMode, AppTheme expectedTheme)
    {
        var path = JsonStore.GetFilePath("settings.json");
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            data = new { isDarkMode }
        }));

        var loaded = await new JsonSettingsRepository().LoadAsync();

        Assert.Null(loaded.Theme);
        Assert.Equal(expectedTheme, loaded.GetEffectiveTheme());
    }

    [Fact]
    public void ExplicitTheme_TakesPrecedenceOverLegacyFlag()
    {
        var settings = new AppSettings { Theme = AppTheme.EasyReading, IsDarkMode = true };

        Assert.Equal(AppTheme.EasyReading, settings.GetEffectiveTheme());
    }

    [Fact]
    public async Task LoadAsync_LegacyPayload_RewritesVersionedEnvelope()
    {
        var path = JsonStore.GetFilePath("settings.json");
        await File.WriteAllTextAsync(path, """
            {
              "defaultOpenDirectory": "C:\\legacy-logs",
              "logFontFamily": "Fira Code",
              "dashboardLoadConcurrency": 6,
              "showFullPathsInDashboard": true,
              "highlightRules": []
            }
            """);

        var repo = new JsonSettingsRepository();

        var loaded = await repo.LoadAsync();

        Assert.Equal(@"C:\legacy-logs", loaded.DefaultOpenDirectory);
        Assert.Equal("Fira Code", loaded.LogFontFamily);
        Assert.Equal(12, loaded.DashboardFontSize);
        Assert.False(loaded.IsDarkMode);
        Assert.True(loaded.ShowFullPathsInDashboard);
        Assert.Empty(loaded.ColorPickerCustomColors);
        Assert.Empty(loaded.DateRollingPatterns);

        using var document = await JsonRepositoryAssertions.LoadPersistedDocumentAsync(_testDir, "settings.json");
        var data = JsonRepositoryAssertions.AssertVersionedEnvelope(document);
        Assert.Equal("Fira Code", data.GetProperty("logFontFamily").GetString());
        Assert.False(data.TryGetProperty("dashboardLoadConcurrency", out _));
        Assert.Empty(data.GetProperty("dateRollingPatterns").EnumerateArray());
    }

    [Fact]
    public async Task LoadAsync_MalformedJson_ThrowsRecoveryExceptionAndPreservesStore()
    {
        const string contents = "{ invalid json";
        var path = JsonStore.GetFilePath("settings.json");
        await File.WriteAllTextAsync(path, contents);

        var repo = new JsonSettingsRepository();

        var ex = await Assert.ThrowsAsync<PersistedStateRecoveryException>(() => repo.LoadAsync());

        Assert.Equal("settings", ex.StoreDisplayName);
        Assert.Equal(path, ex.StorePath);
        Assert.Equal(contents, await File.ReadAllTextAsync(path));
    }

    [Fact]
    public async Task LoadAsync_MissingSchemaVersionInEnvelope_ThrowsRecoveryExceptionAndPreservesStore()
    {
        const string contents = """
            {
              "data": {
                "logFontFamily": "JetBrains Mono"
              }
            }
            """;
        var path = JsonStore.GetFilePath("settings.json");
        await File.WriteAllTextAsync(path, contents);

        var repo = new JsonSettingsRepository();

        var ex = await Assert.ThrowsAsync<PersistedStateRecoveryException>(() => repo.LoadAsync());

        Assert.Equal("settings", ex.StoreDisplayName);
        Assert.Equal(path, ex.StorePath);
        Assert.Equal(contents.ReplaceLineEndings(), (await File.ReadAllTextAsync(path)).ReplaceLineEndings());
    }

    [Fact]
    public async Task LoadAsync_MalformedVersionedPayload_ThrowsRecoveryExceptionAndPreservesStore()
    {
        const string contents = """
            {
              "schemaVersion": 1,
              "data": []
            }
            """;
        var path = JsonStore.GetFilePath("settings.json");
        await File.WriteAllTextAsync(path, contents);

        var repo = new JsonSettingsRepository();

        var ex = await Assert.ThrowsAsync<PersistedStateRecoveryException>(() => repo.LoadAsync());

        Assert.Equal("settings", ex.StoreDisplayName);
        Assert.Equal(path, ex.StorePath);
        Assert.Equal(contents.ReplaceLineEndings(), (await File.ReadAllTextAsync(path)).ReplaceLineEndings());
    }

    [Fact]
    public async Task SaveToFileAsync_WritesVersionedSettingsEnvelope()
    {
        var exportPath = Path.Combine(_testDir, "settings-export.json");
        var repo = new JsonSettingsRepository();
        var settings = new AppSettings
        {
            DefaultOpenDirectory = @"C:\logs",
            LogFontFamily = "Cascadia Code",
            LogFontSize = 15,
            ShowFullPathsInDashboard = true,
            EnableSearchMatchHighlighting = false,
            SearchMatchHighlightColor = "#FFE082",
            ColorPickerCustomColors = new List<string> { "#112233" },
            HighlightRules = new List<LineHighlightRule>
            {
                new()
                {
                    Pattern = "ERROR",
                    IsRegex = true,
                    CaseSensitive = true,
                    Color = "#FFCCCC",
                    IsBackgroundColorEnabled = false,
                    TextColor = "#112233",
                    IsTextColorEnabled = true,
                    IsEnabled = false
                }
            },
            DateRollingPatterns = new List<ReplacementPattern>
            {
                new() { Name = "Daily", FindPattern = ".log", ReplacePattern = ".log{yyyyMMdd}" }
            }
        };

        await repo.SaveToFileAsync(exportPath, settings);

        Assert.False(File.Exists(exportPath + ".tmp"));
        using var document = JsonDocument.Parse(await File.ReadAllTextAsync(exportPath));
        var data = JsonRepositoryAssertions.AssertVersionedEnvelope(document);
        Assert.Equal(@"C:\logs", data.GetProperty("defaultOpenDirectory").GetString());
        Assert.Equal("Cascadia Code", data.GetProperty("logFontFamily").GetString());
        Assert.Equal(15, data.GetProperty("logFontSize").GetInt32());
        Assert.True(data.GetProperty("showFullPathsInDashboard").GetBoolean());
        Assert.False(data.GetProperty("enableSearchMatchHighlighting").GetBoolean());
        Assert.Equal("#FFE082", data.GetProperty("searchMatchHighlightColor").GetString());
        Assert.Equal("#112233", Assert.Single(data.GetProperty("colorPickerCustomColors").EnumerateArray()).GetString());
        var savedRule = Assert.Single(data.GetProperty("highlightRules").EnumerateArray());
        Assert.False(savedRule.GetProperty("isBackgroundColorEnabled").GetBoolean());
        Assert.Equal("#112233", savedRule.GetProperty("textColor").GetString());
        Assert.True(savedRule.GetProperty("isTextColorEnabled").GetBoolean());
        Assert.Single(data.GetProperty("dateRollingPatterns").EnumerateArray());
    }

    [Fact]
    public async Task SaveToFileAndLoadFromFile_RoundTripsAllSettings()
    {
        var exportPath = Path.Combine(_testDir, "settings-export.json");
        var repo = new JsonSettingsRepository();
        var expected = new AppSettings
        {
            DefaultOpenDirectory = @"C:\logs",
            LogFontFamily = "Cascadia Mono",
            LogFontSize = 17,
            ShowFullPathsInDashboard = true,
            EnableSearchMatchHighlighting = false,
            SearchMatchHighlightColor = "#ABCDEF",
            ColorPickerCustomColors = new List<string> { "#112233", "#445566" },
            HighlightRules = new List<LineHighlightRule>
            {
                new()
                {
                    Pattern = "WARN",
                    IsRegex = true,
                    CaseSensitive = true,
                    Color = "#FFCCCC",
                    IsBackgroundColorEnabled = false,
                    TextColor = "#112233",
                    IsTextColorEnabled = true,
                    IsEnabled = false
                }
            },
            DateRollingPatterns = new List<ReplacementPattern>
            {
                new() { Name = "Daily", FindPattern = @"\.log$", IsRegex = true, ReplacePattern = ".log{yyyyMMdd}" }
            }
        };

        await repo.SaveToFileAsync(exportPath, expected);
        var loaded = await repo.LoadFromFileAsync(exportPath);

        Assert.Equal(expected.DefaultOpenDirectory, loaded.DefaultOpenDirectory);
        Assert.Equal(expected.LogFontFamily, loaded.LogFontFamily);
        Assert.Equal(expected.LogFontSize, loaded.LogFontSize);
        Assert.Equal(expected.ShowFullPathsInDashboard, loaded.ShowFullPathsInDashboard);
        Assert.Equal(expected.EnableSearchMatchHighlighting, loaded.EnableSearchMatchHighlighting);
        Assert.Equal(expected.SearchMatchHighlightColor, loaded.SearchMatchHighlightColor);
        Assert.Equal(expected.ColorPickerCustomColors, loaded.ColorPickerCustomColors);
        var rule = Assert.Single(loaded.HighlightRules);
        Assert.Equal("WARN", rule.Pattern);
        Assert.True(rule.IsRegex);
        Assert.True(rule.CaseSensitive);
        Assert.Equal("#FFCCCC", rule.Color);
        Assert.False(rule.IsBackgroundColorEnabled);
        Assert.Equal("#112233", rule.TextColor);
        Assert.True(rule.IsTextColorEnabled);
        Assert.False(rule.IsEnabled);
        var pattern = Assert.Single(loaded.DateRollingPatterns);
        Assert.Equal("Daily", pattern.Name);
        Assert.True(pattern.IsRegex);
        Assert.Equal(".log{yyyyMMdd}", pattern.ReplacePattern);
    }

    [Fact]
    public async Task LoadFromFileAsync_DateRollingPatternWithoutRegexFlagDefaultsToLiteral()
    {
        var importPath = Path.Combine(_testDir, "legacy-settings.json");
        await File.WriteAllTextAsync(importPath, """
            {"schemaVersion":1,"data":{"dateRollingPatterns":[
                {"id":"daily","name":"Daily","findPattern":".log","replacePattern":".log{yyyyMMdd}"}
            ]}}
            """);

        var loaded = await new JsonSettingsRepository().LoadFromFileAsync(importPath);

        Assert.False(Assert.Single(loaded.DateRollingPatterns).IsRegex);
    }

    [Fact]
    public async Task LoadFromFileAsync_MalformedJson_ThrowsInvalidDataException()
    {
        var importPath = Path.Combine(_testDir, "bad-settings.json");
        await File.WriteAllTextAsync(importPath, "{ invalid json");
        var repo = new JsonSettingsRepository();

        var ex = await Assert.ThrowsAsync<InvalidDataException>(() => repo.LoadFromFileAsync(importPath));

        Assert.Contains("not valid WeezTail settings JSON", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.IsNotType<PersistedStateRecoveryException>(ex);
    }

    [Fact]
    public async Task LoadFromFileAsync_LegacyPayload_LoadsSettings()
    {
        var importPath = Path.Combine(_testDir, "legacy-settings.json");
        await File.WriteAllTextAsync(importPath, """
            {
              "defaultOpenDirectory": "C:\\legacy-logs",
              "logFontFamily": "Cascadia Code",
              "logFontSize": 14,
              "showFullPathsInDashboard": true,
              "enableSearchMatchHighlighting": false,
              "searchMatchHighlightColor": "#FFE082",
              "highlightRules": [{ "pattern": "ERROR", "color": "#FFCCCC" }],
              "dateRollingPatterns": []
            }
            """);
        var repo = new JsonSettingsRepository();

        var loaded = await repo.LoadFromFileAsync(importPath);

        Assert.Equal(@"C:\legacy-logs", loaded.DefaultOpenDirectory);
        Assert.Equal("Cascadia Code", loaded.LogFontFamily);
        Assert.Equal(14, loaded.LogFontSize);
        Assert.True(loaded.ShowFullPathsInDashboard);
        Assert.False(loaded.EnableSearchMatchHighlighting);
        Assert.Equal("#FFE082", loaded.SearchMatchHighlightColor);
        var legacyRule = Assert.Single(loaded.HighlightRules);
        Assert.True(legacyRule.IsBackgroundColorEnabled);
        Assert.False(legacyRule.IsTextColorEnabled);
        Assert.Equal("#FFCCCC", legacyRule.Color);
    }

    [Fact]
    public async Task SaveAsync_ConcurrentCalls_SerializesWritesWithoutExceptions()
    {
        var repo = new JsonSettingsRepository();
        var first = new AppSettings
        {
            DefaultOpenDirectory = @"C:\logs\first",
            LogFontFamily = "Consolas",
            HighlightRules = Enumerable.Range(0, 5_000).Select(i => new LineHighlightRule
            {
                Pattern = $"pattern-{i}",
                IsRegex = false,
                CaseSensitive = i % 2 == 0,
                Color = "#FFFFFF",
                IsEnabled = true
            }).ToList()
        };
        var second = new AppSettings
        {
            DefaultOpenDirectory = @"C:\logs\second",
            LogFontFamily = "Cascadia Mono",
            HighlightRules = new List<LineHighlightRule>
            {
                new()
                {
                    Pattern = "ERROR",
                    IsRegex = false,
                    CaseSensitive = false,
                    Color = "#FFCCCC",
                    IsEnabled = true
                }
            }
        };

        var firstSave = Task.Run(() => repo.SaveAsync(first));
        var secondSave = Task.Run(() => repo.SaveAsync(second));

        await Task.WhenAll(firstSave, secondSave);
        var loaded = await repo.LoadAsync();

        if (loaded.DefaultOpenDirectory == @"C:\logs\first")
        {
            Assert.Equal("Consolas", loaded.LogFontFamily);
            Assert.Equal(5_000, loaded.HighlightRules.Count);
        }
        else
        {
            Assert.Equal(@"C:\logs\second", loaded.DefaultOpenDirectory);
            Assert.Equal("Cascadia Mono", loaded.LogFontFamily);
            Assert.Single(loaded.HighlightRules);
            Assert.Equal("ERROR", loaded.HighlightRules[0].Pattern);
        }
    }
}
