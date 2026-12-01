using LogReader.App.Services;
using LogReader.App.ViewModels;
using LogReader.Core.Models;

namespace LogReader.Tests;

public sealed class DashboardModifierServiceTests : IDisposable
{
    private readonly string _tempDirectory = Path.Combine(
        Path.GetTempPath(),
        "WeezTailDashboardModifierServiceTests_" + Guid.NewGuid().ToString("N")[..8]);

    public DashboardModifierServiceTests()
    {
        Directory.CreateDirectory(_tempDirectory);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDirectory))
            Directory.Delete(_tempDirectory, true);
    }

    [Fact]
    public void ResolveRefreshSnapshot_DateRollingRegexTriesLaterRulesForAnExistingFile()
    {
        var basePath = Path.Combine(_tempDirectory, "service.LOG");
        var date = DateTime.Today.AddDays(-1).ToString("yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture);
        var firstCandidate = Path.Combine(_tempDirectory, $"service.LOG.{date}");
        var regexCandidate = Path.Combine(_tempDirectory, $"service.$1.{date}");
        var dashboard = new LogGroupViewModel(
            new LogGroup
            {
                Id = "dashboard",
                Kind = LogGroupKind.Dashboard,
                FileIds = ["file"]
            },
            _ => Task.CompletedTask);
        var service = new DashboardModifierService();
        ReplacementPattern[] patterns =
        [
            new() { FindPattern = "[", IsRegex = true, ReplacePattern = "{yyyyMMdd}" },
            new() { FindPattern = ".log", ReplacePattern = ".LOG.{yyyyMMdd}" },
            new() { FindPattern = @"\.(log)$", IsRegex = true, ReplacePattern = ".$1.{yyyyMMdd}" }
        ];
        service.SetDashboardModifier(dashboard.Id, daysBack: 1, patterns);
        service.SetAdHocModifier(daysBack: 1, patterns, [basePath]);
        var filePaths = new Dictionary<string, string> { ["file"] = basePath };

        var missing = service.ResolveRefreshSnapshot([dashboard], filePaths);
        Assert.Equal(firstCandidate, Assert.Single(missing.DashboardMembers[dashboard.Id]).EffectivePath);
        Assert.Equal(firstCandidate, Assert.Single(missing.AdHocMembers).EffectivePath);

        File.WriteAllText(regexCandidate, "shifted");
        var existing = service.ResolveRefreshSnapshot([dashboard], filePaths);
        Assert.Equal(regexCandidate, Assert.Single(existing.DashboardMembers[dashboard.Id]).EffectivePath);
        Assert.Equal(regexCandidate, Assert.Single(existing.AdHocMembers).EffectivePath);

        File.WriteAllText(firstCandidate, "shifted");
        var bothExist = service.ResolveRefreshSnapshot([dashboard], filePaths);
        Assert.Equal(firstCandidate, Assert.Single(bothExist.DashboardMembers[dashboard.Id]).EffectivePath);
        Assert.Equal(firstCandidate, Assert.Single(bothExist.AdHocMembers).EffectivePath);
    }

    [Fact]
    public void ResolveRefreshSnapshot_TracksEffectivePathsAndSyncsModifierLabels()
    {
        var basePath = Path.Combine(_tempDirectory, "service.log");
        var effectivePath = basePath + DateTime.Today.AddDays(-1).ToString("yyyyMMdd");
        File.WriteAllText(effectivePath, "shifted");

        var dashboard = new LogGroupViewModel(
            new LogGroup
            {
                Id = "dashboard-1",
                Name = "Dashboard",
                Kind = LogGroupKind.Dashboard,
                FileIds = new List<string> { "file-1" }
            },
            _ => Task.CompletedTask);

        var service = new DashboardModifierService();
        service.SetDashboardModifier(
            dashboard.Id,
            daysBack: 1,
            new[]
            {
                new ReplacementPattern
                {
                    FindPattern = ".log",
                    ReplacePattern = ".log{yyyyMMdd}"
                }
            });

        var snapshot = service.ResolveRefreshSnapshot(
            new[] { dashboard },
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["file-1"] = basePath
            });

        var member = Assert.Single(snapshot.DashboardMembers[dashboard.Id]);
        Assert.Equal(effectivePath, member.EffectivePath, ignoreCase: true);
        Assert.True(snapshot.ModifiedPaths.Contains(effectivePath));

        Assert.True(service.TryGetDashboardEffectivePaths(dashboard.Id, out var effectivePaths));
        Assert.Contains(effectivePaths, path => string.Equals(path, effectivePath, StringComparison.OrdinalIgnoreCase));

        service.SyncModifierLabels(new[] { dashboard });
        Assert.Equal("T-1", dashboard.ModifierLabel);
    }
}
