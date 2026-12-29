namespace Quasar.Services.Plugins;

public sealed class QuasarUiPluginHubRefreshService : BackgroundService
{
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromMinutes(15);

    private readonly QuasarUiPluginHubCatalogService _catalog;
    private readonly QuasarShutdownService _shutdown;

    private readonly ILogger<QuasarUiPluginHubRefreshService> _logger;

    public QuasarUiPluginHubRefreshService(
        QuasarUiPluginHubCatalogService catalog,
        QuasarShutdownService shutdown,
        ILogger<QuasarUiPluginHubRefreshService> logger)
    {
        _catalog = catalog;
        _shutdown = shutdown;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await RefreshOnceAsync(stoppingToken);

            using var timer = new PeriodicTimer(RefreshInterval);
            while (await timer.WaitForNextTickAsync(stoppingToken))
                await RefreshOnceAsync(stoppingToken);
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task RefreshOnceAsync(CancellationToken cancellationToken)
    {
        try
        {
            await _catalog.RefreshAsync(cancellationToken);
            await _catalog.RestartAfterAutomaticUpdatesAsync(_shutdown, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Scheduled Quasar Hub refresh failed; keeping cached catalog.");
        }
    }
}
