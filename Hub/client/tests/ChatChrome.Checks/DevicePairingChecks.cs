using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Media;
using HarnessHub.Client.Data.Connection;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.Views.Chat;
using HarnessHub.Client.Views.Settings;
using HarnessHub.Client.Views.Shell;
using HarnessHub.Contracts.Desktop;
using HarnessHub.Contracts.Serialization;

internal static class DevicePairingChecks
{
    public static void Run(Window window, ServerConnectionViewModel server, Action<Button> click,
        Action<Func<bool>> wait, Action<string> save)
    {
        var handler = new PairingServer();
        using var client = new HttpClient(handler);
        var target = new ServerEndpoint("https://hub.example.test", handler.Token);
        var popup = new LinkedDevicesPopup(server, target, client);
        popup.Show(window);
        wait(() => popup.AddDevice.IsEnabled);
        Require(!popup.WifiSection.IsVisible && !popup.StopWifi.IsVisible && popup.Address.Text == target.ServerUrl,
            "A trusted HTTPS server should keep the direct invitation path.");
        click(popup.AddDevice);
        wait(() => popup.Code.Source != null);
        save("pairing-code-narrow.png");
        handler.Scanned = true;
        wait(() => popup.Approve.IsVisible);
        Require(popup.Code.Source == null && popup.DeviceName.Text == "Test tablet" &&
                popup.Digits.Text == "012345" && !handler.Approved, "Approval requires explicit consent.");
        save("pairing-confirm-narrow.png");
        click(popup.Approve);
        wait(() => popup.Devices.Items.Count == 1);
        Require(handler.Approved && popup.Digits.Text.Length == 0, "Approval did not clear the pending request.");
        DockPanel Row()
        {
            popup.UpdateLayout();
            var row = (ContentPresenter)popup.Devices.ItemContainerGenerator.ContainerFromIndex(0);
            return (DockPanel)VisualTreeHelper.GetChild(row, 0);
        }
        CheckBox Permission() => Row().Children.OfType<StackPanel>().Single().Children.OfType<CheckBox>().Single();
        void Toggle()
        {
            var permission = Permission();
            Require(permission.IsEnabled && permission.IsVisible && permission.IsTabStop, "Missing send permission.");
            ((IToggleProvider)new CheckBoxAutomationPeer(permission).GetPattern(PatternInterface.Toggle)!).Toggle();
        }
        Require(!handler.ChatSend && Permission().IsChecked == false, "Pairing enabled sending without consent.");
        Toggle();
        wait(() => handler.ChatSend && popup.Overview.IsEnabled && popup.Devices.Items[0] is LinkedDevice { ChatSend: true });
        Require(Permission().IsChecked == true, "Granted send permission was not displayed.");
        save("pairing-send-narrow.png");
        Toggle();
        wait(() => !handler.ChatSend && popup.Overview.IsEnabled && popup.Devices.Items[0] is LinkedDevice { ChatSend: false });
        Require(handler.Approved && Permission().IsChecked == false, "Revoking send access should preserve read access.");
        handler.RejectSend = true;
        Toggle();
        wait(() => popup.Overview.IsEnabled && popup.Notice.Text.Length > 0);
        Require(!handler.ChatSend && Permission().IsChecked == false, "Failed grant left a stale switch.");
        click(Row().Children.OfType<Button>().Single());
        var confirmation = PopupSurface.Find<BranchForm>(window) ?? throw new InvalidOperationException("Missing unlink confirmation");
        Require(handler.Approved, "Unlink bypassed confirmation.");
        click(confirmation.SubmitButton);
        wait(() => popup.Empty.IsVisible && !handler.Approved);
        click(popup.AddDevice);
        wait(() => popup.Code.Source != null);
        popup.Close();
        wait(() => handler.Cancelled);
        Require(popup.Code.Source == null, "Closing the dialog retained a pairing code.");
        handler.Legacy = handler.Approved = true;
        popup = new LinkedDevicesPopup(server, target, client);
        popup.Show(window);
        wait(() => popup.Devices.Items.Count == 1);
        Require(Permission().Visibility == Visibility.Collapsed, "Legacy server exposed send permission.");
        popup.Close();
    }

    private static void Require(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }

    private sealed class PairingServer : HttpMessageHandler
    {
        private readonly Guid invitation = Guid.NewGuid();
        private readonly Guid id = Guid.NewGuid();
        public string Token { get; } = $"hht.{Guid.NewGuid():N}.{new string('x', 64)}";
        public volatile bool Scanned;
        public volatile bool Approved;
        public volatile bool Cancelled;
        public volatile bool ChatSend;
        public volatile bool RejectSend;
        public volatile bool Legacy;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Require(request.Headers.Authorization?.Parameter == Token, "Unexpected device management credential.");
            var path = request.RequestUri!.AbsolutePath;
            var invitations = LinkedDevices.Path + "/invitations";
            var now = DateTimeOffset.UtcNow;
            if (request.Method == HttpMethod.Get && path == LinkedDevices.Path)
            {
                Require(request.RequestUri!.Query == "?chat_send=1", "Missing permission capability negotiation.");
                if (Legacy) return Ok(new
                {
                    scope = LinkedDevices.Scope,
                    devices = new[] { new { client_id = id, name = "Test tablet", approved_at = now } },
                    pending = (PendingDevice?)null
                });
                return Ok(new DeviceList(LinkedDevices.Scope,
                    Approved ? [new LinkedDevice(id, "Test tablet", now, ChatSend)] : [],
                    Scanned && !Approved ? new PendingDevice(invitation, id, "Test tablet", "012345", now.AddSeconds(90)) : null, true));
            }
            if (request.Method == HttpMethod.Post && path == invitations)
            {
                Scanned = false;
                return Ok(new DeviceInvitation(invitation, $"hhi.{Token.Split('.')[1]}.{new string('y', 64)}", now.AddSeconds(90)));
            }
            if (request.Method == HttpMethod.Post && path == $"{invitations}/{invitation}/approve/{id}") Approved = true;
            else if (request.Method == HttpMethod.Post && path == $"{LinkedDevices.Path}/{id}/chat-send/true")
            {
                if (RejectSend) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden));
                ChatSend = true;
            }
            else if (request.Method == HttpMethod.Post && path == $"{LinkedDevices.Path}/{id}/chat-send/false") ChatSend = false;
            else if (request.Method == HttpMethod.Delete && path == $"{LinkedDevices.Path}/{id}") Approved = false;
            else if (request.Method == HttpMethod.Delete && path == $"{invitations}/{invitation}") Cancelled = true;
            else throw new InvalidOperationException("Unexpected pairing request.");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
        }

        private static Task<HttpResponseMessage> Ok<T>(T body) => Task.FromResult(
            new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(body, options: HarnessJson.Options) });
    }
}
