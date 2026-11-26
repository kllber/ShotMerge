using System.Runtime.InteropServices;

namespace ShotMerge.Secondary;

internal static class NativeMessage
{
    public static void ShowError(string message)
    {
        if (OperatingSystem.IsWindows())
        {
            try
            {
                MessageBoxW(IntPtr.Zero, message, "ShotMerge 次要机", 0x00000010);
                return;
            }
            catch
            {
                // fall through
            }
        }

        Console.Error.WriteLine(message);
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int MessageBoxW(IntPtr hWnd, string text, string caption, uint type);
}
