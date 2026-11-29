using Quasar.Ui;
using Quasar.Components.Shared;
using Quasar.Client.Ui;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Quasar.Components.Layout;
using Xunit;

namespace Quasar.Tests;

public sealed class QuasarControlDialogTests
{
    [Fact]
    public async Task UnavailableRestartIsDisabledAndExplainsRepair()
    {
        await using var context = new QuasarBunitContext();
        context.Services.AddQuasarUi();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        var provider = context.Render<QuasarDialogHost>();
        await provider.InvokeAsync(() => context.Services.GetRequiredService<IQuasarDialogService>()
            .ShowAsync<QuasarControlDialog>("Quasar power", new QuasarDialogParameters
            {
                [nameof(QuasarControlDialog.IsRestartAvailable)] = false,
                [nameof(QuasarControlDialog.RestartUnavailableReason)] = "Repair the native updater service.",
            }));
        Assert.True(provider.FindAll("button").Single(button => button.TextContent.Contains("Restart Quasar")).HasAttribute("disabled"));
    }

    [Theory]
    [InlineData("Shutdown Quasar", QuasarControlAction.ShutdownQuasar)]
    [InlineData("Restart Quasar", QuasarControlAction.RestartQuasar)]
    public async Task ConfirmReturnsSelectedAction(string buttonText, QuasarControlAction action)
    {
        await using var context = new QuasarBunitContext();
        context.Services.AddQuasarUi();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        var provider = context.Render<QuasarDialogHost>();
        IQuasarDialogReference dialog = null!;
        await provider.InvokeAsync(async () => dialog = await context.Services
            .GetRequiredService<IQuasarDialogService>().ShowAsync<QuasarControlDialog>("Quasar power",
                new QuasarDialogParameters { [nameof(QuasarControlDialog.IsRestartAvailable)] = true }));

        provider.FindAll("button").Single(button => button.TextContent.Contains(buttonText)).Click();
        provider.FindAll("button").Single(button => button.TextContent.Contains(buttonText)).Click();

        var result = await dialog.Result.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.NotNull(result);
        Assert.False(result.Canceled);
        Assert.Equal(action, result.Data);
    }

    [Fact]
    public async Task RestartConfirmationWarnsBeforeApplyingThePendingUpdate()
    {
        await using var context = new QuasarBunitContext();
        context.Services.AddQuasarUi();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        var provider = context.Render<QuasarDialogHost>();
        IQuasarDialogReference dialog = null!;
        await provider.InvokeAsync(async () => dialog = await context.Services.GetRequiredService<IQuasarDialogService>()
            .ShowAsync<QuasarControlDialog>("Quasar power", new QuasarDialogParameters
            {
                [nameof(QuasarControlDialog.IsRestartAvailable)] = true,
                [nameof(QuasarControlDialog.PendingUpdateVersion)] = "1.6.0.99",
            }));
        provider.FindAll("button").Single(button => button.TextContent.Contains("Restart Quasar")).Click();
        Assert.Contains("Quasar 1.6.0.99 will also be installed during this restart.", provider.Markup);
        Assert.False(dialog.Result.IsCompleted);
        provider.FindAll("button").Single(button => button.TextContent.Contains("Update and Restart Quasar")).Click();
        Assert.Equal(QuasarControlAction.RestartQuasar, (await dialog.Result.WaitAsync(TimeSpan.FromSeconds(2)))!.Data);
    }
}
