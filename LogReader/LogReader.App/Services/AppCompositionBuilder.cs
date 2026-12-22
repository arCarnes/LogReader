namespace LogReader.App.Services;

using LogReader.App.ViewModels;
using LogReader.Core.Interfaces;
using LogReader.Infrastructure.Repositories;
using LogReader.Infrastructure.Services;

internal interface IAppCompositionBuilder
{
    AppComposition Build(bool enableLifecycleTimer = true);
}

internal sealed class AppCompositionBuilder : IAppCompositionBuilder
{
    public AppComposition Build(bool enableLifecycleTimer = true)
    {
        ILogFileRepository fileRepo = new JsonLogFileRepository();
        ILogGroupRepository groupRepo = new JsonLogGroupRepository(fileRepo);
        ISettingsRepository settingsRepo = new JsonSettingsRepository();
        ILogReaderService logReader = new ChunkedLogReaderService();
        ISearchService searchService = new SearchService();
        IFileTailService tailService = new FileTailService();
        IEncodingDetectionService encodingDetectionService = new FileEncodingDetectionService();

        try
        {
            var workspace = new WorkspaceServicesFactory(fileRepo, groupRepo, logReader, tailService,
                encodingDetectionService, WpfUiDispatcher.Instance, useByteNavigation: true);
            var mainViewModel = new MainViewModel(
                fileRepo,
                groupRepo,
                settingsRepo,
                logReader,
                searchService,
                tailService,
                encodingDetectionService,
                enableLifecycleTimer,
                fileDialogService: null,
                messageBoxService: null,
                settingsDialogService: null,
                bulkOpenPathsDialogService: null,
                settingsViewModelFactory: null,
                persistedStateRecoveryCoordinator: null,
                workspaceFactory: workspace,
                logAppearanceService: null,
                tabLifecycleScheduler: null,
                fileCatalogService: null,
                tabWorkspace: null,
                dashboardWorkspace: null,
                uiStateRepository: new JsonUiStateRepository());

            return new AppComposition(mainViewModel, tailService);
        }
        catch
        {
            tailService.Dispose();
            throw;
        }
    }
}
