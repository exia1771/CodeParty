using System.ComponentModel;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using HarnessHub.Client.Data;
using HarnessHub.Client.Data.Connection;
using HarnessHub.Client.Localization;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.Views.Chat;
using HarnessHub.Contracts.Desktop;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Remote;
using QRCoder;

namespace HarnessHub.Client.Views.Settings;

public partial class LinkedDevicesPopup : SettingsEditorPopup
{
    private readonly ServerConnection connection;
    private readonly ServerEndpoint endpoint;
    private readonly RemoteServiceFactory remote;
    private readonly CancellationTokenSource lifetime = new();
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private Guid? invitation;
    private DateTimeOffset expires;
    private PendingDevice? pending;
    private bool polling;
    private bool submitting;
    private bool supportsDevices;
    private bool Local => ServerEndpoint.IsLoopbackServer(endpoint.ServerUrl);

    internal LinkedDevicesPopup(ServerConnectionViewModel server, ServerEndpoint endpoint, HttpClient? client = null)
    {
        InitializeComponent();
        DataContext = server;
        connection = server.Connection;
        this.endpoint = endpoint;
        remote = new RemoteServiceFactory(ServerConnection.Options(endpoint, connection.ClientId), client);
        Address.Text = endpoint.ServerUrl;
        connection.PropertyChanged += ConnectionChanged;
        timer.Tick += Tick;
        Loaded += async (_, _) => await RefreshAsync();
        Closed += OnClosed;
    }

    private void ConnectionChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!connection.IsConnected || connection.Endpoint != endpoint) Close();
    }

    private async void OnClosed(object? sender, EventArgs e)
    {
        connection.PropertyChanged -= ConnectionChanged;
        lifetime.Cancel();
        var id = invitation;
        ClearInvitation();
        if (id.HasValue) await DiscardAsync(id.Value);
        remote.Dispose();
        lifetime.Dispose();
    }

    private async Task DiscardAsync(Guid id)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        try { await remote.CancelInvitationAsync(id, timeout.Token); }
        catch (Exception) { /* The server independently expires an unconfirmed invitation. */ }
    }

    private void ClearInvitation()
    {
        timer.Stop();
        invitation = null;
        pending = null;
        Code.Source = null;
        Digits.Text = DeviceName.Text = Remaining.Text = string.Empty;
        Pair.Visibility = Check.Visibility = Visibility.Collapsed;
        Overview.Visibility = Visibility.Visible;
    }

    private static string Explain(Exception error) => error switch
    {
        HarnessHubBusinessException { Code: "DEVICE_LIMIT" } => Loc.T("Devices.Limit"),
        HarnessHubBusinessException { Code: "RATE_LIMITED" } => Loc.T("Devices.Retry"),
        HarnessHubBusinessException { Code: BusinessErrorCodes.UnsupportedContractVersion or BusinessErrorCodes.NotFound }
            => Loc.T("Devices.Unsupported"),
        HarnessHubBusinessException => UiError.From(error).Message,
        _ => Loc.T("Devices.Failed")
    };

    private async Task RefreshAsync()
    {
        supportsDevices = false;
        Overview.IsEnabled = false;
        try
        {
            var list = await remote.GetLinkedDevicesAsync(lifetime.Token);
            if (!IsOpen) return;
            if (list.Scope != LinkedDevices.Scope) { Notice.Text = Loc.T("Devices.Unsupported"); return; }
            Devices.DataContext = list;
            Empty.Visibility = list.Devices.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            supportsDevices = true;
            Notice.Text = string.Empty;
        }
        catch (Exception error) { if (IsOpen) Notice.Text = Explain(error); }
        finally
        {
            if (!supportsDevices) Devices.DataContext = null;
            if (IsOpen) UpdateActions();
        }
    }

    private void UpdateActions()
    {
        Overview.IsEnabled = true;
        var running = Local && connection.Wifi.Address is not null;
        Address.Text = running ? connection.Wifi.Url ?? endpoint.ServerUrl : endpoint.ServerUrl;
        StopWifi.Visibility = running ? Visibility.Visible : Visibility.Collapsed;
        var ready = Local ? running && connection.Wifi.CertificateDer is not null : CanInvite(endpoint.ServerUrl);
        AddDevice.Visibility = !Local || ready ? Visibility.Visible : Visibility.Collapsed;
        AddDevice.IsEnabled = supportsDevices && ready;
        WifiSection.Visibility = Local && (supportsDevices || running) ? Visibility.Visible : Visibility.Collapsed;
        if (!Local) return;
        WifiSetup.Visibility = StartWifi.Visibility = Visibility.Collapsed;
        TrustNetwork.IsChecked = false;
        if (running || !supportsDevices) return;
        try
        {
            var addresses = WifiBridge.Addresses();
            if (addresses.Count == 0) { Notice.Text = Loc.T("Devices.Local"); return; }
            WifiAddresses.ItemsSource = addresses;
            WifiAddresses.SelectedIndex = 0;
            WifiSetup.Visibility = StartWifi.Visibility = Visibility.Visible;
        }
        catch (System.Net.NetworkInformation.NetworkInformationException)
        {
            Notice.Text = Loc.T("Devices.Local");
        }
    }

    private async void OnStartWifi(object sender, RoutedEventArgs e)
    {
        if (!Local || !StartWifi.IsEnabled || !supportsDevices || TrustNetwork.IsChecked != true ||
            WifiAddresses.SelectedItem is not string address || connection.Endpoint != endpoint ||
            !connection.IsConnected || connection.Wifi.Address is not null) return;
        Overview.IsEnabled = false;
        Notice.Text = string.Empty;
        try { await connection.Wifi.StartAsync(endpoint, address, lifetime.Token); }
        catch (Exception) { if (IsOpen) Notice.Text = Loc.T("Devices.StartFailed"); }
        finally { if (IsOpen) UpdateActions(); }
    }

    private async void OnStopWifi(object sender, RoutedEventArgs e)
    {
        if (!Local || !StopWifi.IsEnabled || invitation.HasValue || connection.Wifi.Address is null) return;
        Overview.IsEnabled = false;
        Notice.Text = string.Empty;
        try { await connection.Wifi.StopAsync(); }
        catch (Exception) { if (IsOpen) Notice.Text = Loc.T("Devices.StopFailed"); }
        finally { if (IsOpen) UpdateActions(); }
    }

    internal static bool CanInvite(string address) =>
        Uri.TryCreate(address, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps &&
        !ServerEndpoint.IsLoopbackServer(address) && uri.UserInfo.Length == 0 &&
        uri.Query.Length == 0 && uri.Fragment.Length == 0 && uri.AbsolutePath == "/";

    internal static string PairingPayload(string address, string invitationToken, string? certificateDer = null)
    {
        if (!CanInvite(address) || !TenantProtocol.TryReadTenantId(invitationToken, LinkedDevices.InvitationPrefix, out _))
            throw new ArgumentException("Invalid pairing data.");
        if (certificateDer is null)
            return JsonSerializer.Serialize(new { version = 1, server_url = address, invitation_token = invitationToken }, HarnessJson.Options);
        if (certificateDer.Length == 0 || !WifiBridge.IsPrivateIPv4(new Uri(address).Host))
            throw new ArgumentException("Invalid Wi-Fi pairing data.");
        // The byte[] converter writes compact standard Base64 without escaping '+'.
        return JsonSerializer.Serialize(new
        {
            version = 2, server_url = address, invitation_token = invitationToken,
            certificate_der = Convert.FromBase64String(certificateDer)
        }, HarnessJson.Options);
    }

    internal static BitmapSource RenderCode(string address, string invitationToken, string? certificateDer = null)
    {
        var payload = PairingPayload(address, invitationToken, certificateDer);
        using var data = QRCodeGenerator.GenerateQrCode(payload, QRCodeGenerator.ECCLevel.M);
        var size = data.ModuleMatrix.Count;
        var pixels = new byte[size * size];
        for (var y = 0; y < size; y++)
            for (var x = 0; x < size; x++)
                pixels[y * size + x] = data.ModuleMatrix[y][x] ? (byte)0 : (byte)255;
        var bitmap = BitmapSource.Create(size, size, 96, 96, PixelFormats.Gray8, null, pixels, size);
        bitmap.Freeze();
        return bitmap;
    }

    private async void OnAdd(object sender, RoutedEventArgs e)
    {
        if (!AddDevice.IsEnabled || invitation.HasValue) return;
        // Never use the selected text as the QR endpoint. Only the listener that
        // actually started can supply the device address and its trust anchor.
        var address = Local ? connection.Wifi.Url : endpoint.ServerUrl;
        var certificate = Local ? connection.Wifi.CertificateDer : null;
        if (address is null || !CanInvite(address) || (Local && certificate is null)) return;
        Overview.IsEnabled = false;
        Notice.Text = string.Empty;
        try
        {
            var issued = await remote.InviteDeviceAsync(lifetime.Token);
            if (!IsOpen) return;
            invitation = issued.InvitationId;
            expires = issued.ExpiresAt;
            if (Local && (connection.Wifi.Url != address || connection.Wifi.CertificateDer != certificate))
                throw new InvalidOperationException("Wi-Fi listener changed.");
            Code.Width = Code.Height = Local ? 310 : 224;
            Code.Source = RenderCode(address, issued.InvitationToken, certificate);
            Code.Visibility = Pair.Visibility = Visibility.Visible;
            Overview.Visibility = Visibility.Collapsed;
            timer.Start();
            Tick(null, EventArgs.Empty);
        }
        catch (Exception error)
        {
            if (!IsOpen) return;
            Notice.Text = Explain(error);
            if (invitation is { } id) { ClearInvitation(); await DiscardAsync(id); }
            if (IsOpen) UpdateActions();
        }
    }

    private async void Tick(object? sender, EventArgs args)
    {
        if (invitation is not { } id || submitting) return;
        var seconds = (int)Math.Ceiling((expires - DateTimeOffset.UtcNow).TotalSeconds);
        if (seconds <= 0)
        {
            ClearInvitation();
            Notice.Text = Loc.T("Devices.Expired");
            UpdateActions();
            return;
        }
        Remaining.Text = Loc.F(pending is null ? "Devices.Scan" : "Devices.Countdown", seconds);
        if (polling || pending is not null) return;
        polling = true;
        try
        {
            var list = await remote.GetLinkedDevicesAsync(lifetime.Token);
            if (invitation != id) return;
            Notice.Text = string.Empty;
            if (list.Pending is not { } claim || claim.InvitationId != id) return;
            pending = claim;
            Remaining.Text = Loc.F("Devices.Countdown", seconds);
            Code.Source = null;
            Code.Visibility = Visibility.Collapsed;
            DeviceName.Text = claim.Name;
            Digits.Text = claim.Code;
            Check.Visibility = Visibility.Visible;
        }
        catch (Exception error) { if (invitation == id) Notice.Text = Explain(error); }
        finally { polling = false; }
    }

    private async void OnApprove(object sender, RoutedEventArgs e)
    {
        if (submitting || pending is not { } claim) return;
        submitting = true;
        Pair.IsEnabled = false;
        try
        {
            await remote.ApproveDeviceAsync(claim, lifetime.Token);
            ClearInvitation();
            if (IsOpen) await RefreshAsync();
        }
        catch (Exception error)
        {
            if (!IsOpen) return;
            ClearInvitation();
            await RefreshAsync();
            Notice.Text = error is HarnessHubBusinessException { Code: BusinessErrorCodes.NotFound }
                ? Loc.T("Devices.Expired") : Explain(error);
        }
        finally { submitting = false; Pair.IsEnabled = true; }
    }

    private async void OnCancel(object sender, RoutedEventArgs e)
    {
        if (invitation is not { } id || submitting) return;
        ClearInvitation();
        await DiscardAsync(id);
        if (IsOpen) await RefreshAsync();
    }

    private async void OnChatSend(object sender, RoutedEventArgs e)
    {
        if (!IsOpen || Devices.DataContext is not DeviceList { SupportsChatSend: true } list ||
            sender is not CheckBox { IsEnabled: true, IsVisible: true, DataContext: LinkedDevice device, IsChecked: bool enabled } ||
            enabled == device.ChatSend || !list.Devices.Contains(device)) return;
        Overview.IsEnabled = false;
        Notice.Text = string.Empty;
        string? failure = null;
        try { await remote.SetDeviceChatSendAsync(device.ClientId, enabled, lifetime.Token); }
        catch (Exception error) { failure = Explain(error); }
        // Reconcile with the current list even when the response was lost.
        if (!IsOpen) return;
        await RefreshAsync();
        if (!IsOpen || Devices.DataContext is not DeviceList current) return;
        if (current.SupportsChatSend && current.Devices.Any(d => d.ClientId == device.ClientId && d.ChatSend == enabled))
            return;
        Notice.Text = failure ?? Loc.F("Devices.ChatSendUnconfirmed", device.Name);
        Notice.BringIntoView();
    }

    private async void OnRevoke(object sender, RoutedEventArgs e)
    {
        if (Owner is null || sender is not Button { DataContext: LinkedDevice device }) return;
        if (await BranchForm.AskDeleteAsync(Owner, new ConfirmRequest(Loc.T("Devices.Revoke"),
            Loc.F("Devices.Remove", device.Name), Loc.T("Devices.Revoke"), async () =>
            {
                try { await remote.RevokeDeviceAsync(device.ClientId, lifetime.Token); return null; }
                catch (HarnessHubBusinessException error) when (error.Code == BusinessErrorCodes.NotFound)
                {
                    // Another desktop may already have unlinked this device.
                    return null;
                }
                catch (Exception error) { return Explain(error); }
            })) && IsOpen)
            await RefreshAsync();
    }
}
