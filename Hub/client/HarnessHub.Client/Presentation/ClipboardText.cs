using System.Runtime.InteropServices;
using System.Windows;

namespace HarnessHub.Client.Presentation;

/// <summary>Copies text to the clipboard, retrying briefly when another process holds it.</summary>
public static class ClipboardText
{
    public const string BusyMessage = "剪贴板正被别的程序占用，没能复制。可以在文本框里手动全选复制。";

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
