using Microsoft.Extensions.DependencyInjection;

namespace Quasar.Tests;

/// <summary>HTTP clients whose requests all go to one handler, made the way Quasar makes its own.</summary>
internal sealed class HandlerHttp : IDisposable
{
    private readonly ServiceProvider _services;

    public HandlerHttp(HttpMessageHandler handler)
    {
        var services = new ServiceCollection();
        services.AddHttpClient(nameof(HandlerHttp)).ConfigurePrimaryHttpMessageHandler(() => handler);
        _services = services.BuildServiceProvider();
    }

    public HttpClient CreateClient() => _services.GetRequiredService<IHttpClientFactory>().CreateClient(nameof(HandlerHttp));

    public void Dispose() => _services.Dispose();
}
