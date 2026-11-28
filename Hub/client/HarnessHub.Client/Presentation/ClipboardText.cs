using System.Runtime.InteropServices;
using System.Windows;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.Presentation;

/// <summary>Copies text to the clipboard, retrying briefly when another process holds it.</summary>
public static class ClipboardText
{
    public static string BusyMessage => Loc.T("Ui.0121");

    public static bool TrySet(string value)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                Clipboard.SetText(value);
                return true;
            }
            catch (ExternalException)
            {
                Thread.Sleep(30);
            }
        }

        return false;
    }
}
