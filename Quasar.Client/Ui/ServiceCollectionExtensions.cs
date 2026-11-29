using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Quasar.Client.Ui.Dialogs;
using Quasar.Client.Ui.Toasts;
using Quasar.Ui;
using Quasar.Ui.Components;

namespace Quasar.Client.Ui;

/// <summary>
/// Registers the native Quasar dialog and toast services.
/// </summary>
public static class QuasarUiServiceCollectionExtensions
{
    /// <summary>
    /// Adds the native dialog and toast services to the dashboard container.
    /// </summary>
    /// <param name="services">The application service collection.</param>
    /// <param name="configureToasts">
    /// Optional callback that changes global toast placement, stack size,
    /// duplicate handling and navigation behavior. The values are copied into a singleton options
    /// object; later changes to the callback's local object have no effect.
    /// A later configured call replaces the previous options; an unconfigured
    /// call keeps the existing options.
    /// </param>
    /// <exception cref="InvalidOperationException">
    /// <c>MaxVisibleToasts</c> is below 1, or <c>Position</c> is not one of the <see cref="QuasarToastPosition"/> values.
    /// Nothing is registered in that case.
    /// </exception>
    /// <remarks>
    /// <para>
    /// The concrete services are scoped and shared through their public
    /// interfaces, so a page and a dialog in the same browser application see
    /// the same dialog stack and toast list. <see cref="TimeProvider.System"/>
    /// is registered with <c>TryAdd</c>, so tests can substitute a fake time
    /// provider before calling this method.
    /// </para>
    /// <para>
    /// The application must render <c>QuasarDialogHost</c> and
    /// <c>QuasarToastHost</c> once, normally in the shell layout. Without the
    /// dialog host, a dialog or message box that is asked for is not shown: it completes at
    /// once as Cancelled and a warning is written to the log. Without the toast host a toast is tracked but never seen.
    /// </para>
    /// </remarks>
    /// <example>
    /// <code>
    /// builder.Services.AddQuasarUi(options =&gt;
    /// {
    ///     options.Position = QuasarToastPosition.BottomRight;
    ///     options.MaxVisibleToasts = 3;
    /// });
    /// </code>
    /// </example>
    public static IServiceCollection AddQuasarUi(
        this IServiceCollection services,
        Action<QuasarToastHostOptions>? configureToasts = null) =>
        AddQuasarUi(services, configureToasts, configureGrid: null);

    /// <summary>
    /// Adds the native dialog and toast services, and sets the app-wide defaults of <see cref="QuasarGrid"/>.
    /// </summary>
    /// <param name="services">The application service collection.</param>
    /// <param name="configureToasts">Optional toast settings, as in the overload without grid settings.</param>
    /// <param name="configureGrid">
    /// Optional callback that changes the app-wide grid defaults, for example
    /// <c>grid =&gt; grid.FollowWindow = true</c>. The values are copied into a singleton; a later configured call replaces
    /// them, an unconfigured call keeps them. A grid's own <see cref="QuasarGrid.FollowWindow"/> still wins.
    /// </param>
    /// <example>
    /// <code>
    /// builder.Services.AddQuasarUi(configureToasts: null, configureGrid: grid =&gt; grid.FollowWindow = true);
    /// </code>
    /// </example>
    public static IServiceCollection AddQuasarUi(
        this IServiceCollection services,
        Action<QuasarToastHostOptions>? configureToasts,
        Action<QuasarGridOptions>? configureGrid)
    {
        ArgumentNullException.ThrowIfNull(services);

        // Every option is read and checked before anything is registered, so a refused setting leaves the services as they were.
        var toastOptions = new QuasarToastHostOptions();
        configureToasts?.Invoke(toastOptions);
        if (toastOptions.MaxVisibleToasts < 1)
            throw new InvalidOperationException("MaxVisibleToasts must be at least 1.");
        if (!Enum.IsDefined(toastOptions.Position))
            throw new InvalidOperationException("Position must be one of the QuasarToastPosition values.");

        var gridOptions = new QuasarGridOptions();
        configureGrid?.Invoke(gridOptions);
        var registeredGrid = new QuasarGridOptions { FollowWindow = gridOptions.FollowWindow };
        if (configureGrid is not null)
            services.Replace(ServiceDescriptor.Singleton(registeredGrid));
        else
            services.TryAddSingleton(registeredGrid);

        var registeredOptions = toastOptions.Copy();

        services.TryAddSingleton(TimeProvider.System);
        if (configureToasts is not null)
            services.Replace(ServiceDescriptor.Singleton(registeredOptions));
        else
            services.TryAddSingleton(registeredOptions);
        services.TryAddScoped<QuasarDialogService>();
        services.TryAddScoped<IQuasarDialogService>(provider => provider.GetRequiredService<QuasarDialogService>());
        services.TryAddScoped<QuasarToastService>();
        services.TryAddScoped<IQuasarToastService>(provider => provider.GetRequiredService<QuasarToastService>());
        return services;
    }
}
