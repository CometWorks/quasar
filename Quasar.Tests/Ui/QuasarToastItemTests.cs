using Bunit;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Time.Testing;
using Quasar.Client.Ui.Toasts;
using Quasar.Components.Shared;
using Quasar.Ui;
using Xunit;

namespace Quasar.Tests.Ui;

public sealed class QuasarToastItemTests
{
    [Fact]
    public async Task PointerAndFocusPauseTogether()
    {
        var time = new FakeTimeProvider();
        using var service = new QuasarToastService(time, new QuasarToastHostOptions());
        using var context = new QuasarBunitContext();
        context.Services.AddLogging();
        service.Add("Paused", QuasarSeverity.Normal, options => options.Duration = TimeSpan.FromSeconds(10));
        var toast = Assert.Single(service.Snapshot);
        context.Services.Replace(ServiceDescriptor.Singleton(service));
        context.Services.Replace(ServiceDescriptor.Singleton<IQuasarToastService>(service));

        using var cut = context.Render<QuasarToastItem>(parameters => parameters.Add(p => p.Toast, toast));
        var element = cut.Find(".quasar-toast");

        await cut.InvokeAsync(() => element.PointerEnterAsync(new PointerEventArgs { PointerType = "mouse" }));
        await cut.InvokeAsync(() => element.FocusInAsync(new FocusEventArgs()));
        await cut.InvokeAsync(() => element.PointerLeaveAsync(new PointerEventArgs { PointerType = "mouse" }));

        time.Advance(TimeSpan.FromSeconds(10));
        Assert.Single(service.Snapshot);

        await cut.InvokeAsync(() => element.FocusOutAsync(new FocusEventArgs()));
        time.Advance(TimeSpan.FromSeconds(10));

        await cut.WaitForAssertionAsync(() => Assert.Empty(service.Snapshot));
    }
}
