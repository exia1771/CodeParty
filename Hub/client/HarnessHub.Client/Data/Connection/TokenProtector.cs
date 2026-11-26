using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace HarnessHub.Client.Data.Connection;

/// <summary>
/// Windows DPAPI (current user scope) for the desktop access token, so the saved connection file never
/// holds it in clear text. Called directly through crypt32 to avoid an extra package dependency.
/// </summary>
internal static class TokenProtector
{
    // Distinguishes this app's blobs from other DPAPI users of the same account.
    private static readonly byte[] Entropy = "HarnessHub.Client.DesktopToken.v1"u8.ToArray();

    private const int CryptProtectUiForbidden = 0x1;

    public static string Protect(string token)
    {
        var plain = Encoding.UTF8.GetBytes(token);
        try
        {
            return Convert.ToBase64String(Transform(plain, protect: true));
        }
        finally
        {
            Array.Clear(plain);
        }
    }

    /// <summary>The token, or null when the blob is damaged or belongs to another Windows user.</summary>
    public static string? Unprotect(string protectedToken)
    {
        try
        {
            var plain = Transform(Convert.FromBase64String(protectedToken), protect: false);
            try
            {
                return Encoding.UTF8.GetString(plain);
            }
            finally
            {
                Array.Clear(plain);
            }
        }
        catch (Exception exception) when (exception is FormatException or Win32Exception)
        {
            return null;
        }
    }

    private static byte[] Transform(byte[] input, bool protect)
    {
        var inputHandle = GCHandle.Alloc(input, GCHandleType.Pinned);
        var entropyHandle = GCHandle.Alloc(Entropy, GCHandleType.Pinned);
        var outBlob = default(DataBlob);
        try
        {
            var inBlob = new DataBlob { Size = input.Length, Data = inputHandle.AddrOfPinnedObject() };
            var entropyBlob = new DataBlob { Size = Entropy.Length, Data = entropyHandle.AddrOfPinnedObject() };
            var ok = protect
                ? CryptProtectData(ref inBlob, null, ref entropyBlob, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, ref outBlob)
                : CryptUnprotectData(ref inBlob, IntPtr.Zero, ref entropyBlob, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, ref outBlob);
            if (!ok)
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }

            var output = new byte[outBlob.Size];
            Marshal.Copy(outBlob.Data, output, 0, outBlob.Size);
            return output;
        }
        finally
        {
            if (outBlob.Data != IntPtr.Zero)
            {
                // Clear the unmanaged copy before handing it back to the system.
                Marshal.Copy(new byte[outBlob.Size], 0, outBlob.Data, outBlob.Size);
                LocalFree(outBlob.Data);
            }

            inputHandle.Free();
            entropyHandle.Free();
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int Size;
        public IntPtr Data;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(
        ref DataBlob dataIn,
        string? description,
        ref DataBlob entropy,
        IntPtr reserved,
        IntPtr prompt,
        int flags,
        ref DataBlob dataOut);

    [DllImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(
        ref DataBlob dataIn,
        IntPtr description,
        ref DataBlob entropy,
        IntPtr reserved,
        IntPtr prompt,
        int flags,
        ref DataBlob dataOut);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);
}
