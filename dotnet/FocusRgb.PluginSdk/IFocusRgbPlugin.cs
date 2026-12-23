using FocusRgb.Contracts;

namespace FocusRgb.PluginSdk
{
    /// <summary>Lets a plugin publish protocol notifications and stderr logs through the server.</summary>
    public interface IPluginHost
    {
        Task NotifyStatusChangedAsync(CancellationToken cancellationToken = default);
        Task NotifyDriverStatusChangedAsync(CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        Task LogAsync(string message, CancellationToken cancellationToken = default);
    }

    /// <summary>Implements the stable methods in the FocusRGB 1.8 process-plugin contract.</summary>
    public interface IFocusRgbPlugin
    {
        void Connect(IPluginHost host)
        {
        }

        Task<InitializeResult> InitializeAsync(
            InitializeParameters parameters,
            CancellationToken cancellationToken);

        Task<PluginStatusResult> GetStatusAsync(CancellationToken cancellationToken);

        Task<PluginCatalogResult> ListCatalogAsync(
            CatalogListParameters parameters,
            CancellationToken cancellationToken);

        Task<BindingApplyResult> ApplyBindingAsync(
            BindingApplyParameters parameters,
            CancellationToken cancellationToken);

        Task<BindingReleaseResult> ReleaseBindingAsync(
            BindingReleaseParameters parameters,
            CancellationToken cancellationToken);

        /// <summary>Deactivate external output when advertising plugin.deactivate in protocol 1.4.</summary>
        Task<PluginDeactivateResult> DeactivateAsync(CancellationToken cancellationToken) =>
            Task.FromResult(new PluginDeactivateResult { Outcome = "nothing-to-deactivate" });

        Task<DriverDevicesListResult> ListDriverDevicesAsync(CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        Task<DriverFrameResult> WriteDriverFrameAsync(
            DriverFrameParameters parameters, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        Task<DriverReleaseResult> ReleaseDriverAsync(
            DriverReleaseParameters parameters, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        /// <summary>Replace all preview devices and clear previous pixels.</summary>
        Task OnPreviewInventoryAsync(IReadOnlyList<PreviewDriver> drivers, CancellationToken cancellationToken) =>
            Task.CompletedTask;

        /// <summary>Mirror one qualified device. Empty zones clear it on release.</summary>
        Task OnPreviewFrameAsync(DriverFrameDevice frame, CancellationToken cancellationToken) =>
            Task.CompletedTask;

        Task ShutdownAsync(CancellationToken cancellationToken);
    }
}
