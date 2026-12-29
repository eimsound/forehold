using System.Runtime.InteropServices;
using System.Text;

namespace Forehold.Desktop;

// Read the ordered UI languages before creating the window. A bundle's development
// language can make CurrentUICulture English even on a Chinese macOS desktop.
internal static class MacLanguages
{
    const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    const uint Utf8 = 0x08000100;

    internal static string[] Read()
    {
        var languages = CFLocaleCopyPreferredLanguages();
        if (languages == 0) return [];
        try
        {
            var count = CFArrayGetCount(languages);
            var tags = new List<string>();
            var buffer = new byte[128];
            for (nint i = 0; i < count; i++)
            {
                var tag = CFArrayGetValueAtIndex(languages, i);
                if (tag != 0 && CFStringGetCString(tag, buffer, buffer.Length, Utf8) != 0)
                    tags.Add(Encoding.UTF8.GetString(buffer, 0, Array.IndexOf(buffer, (byte)0)));
            }
            return tags.ToArray();
        }
        finally { CFRelease(languages); }
    }

    [DllImport(CoreFoundation)] static extern nint CFLocaleCopyPreferredLanguages();
    [DllImport(CoreFoundation)] static extern nint CFArrayGetCount(nint array);
    [DllImport(CoreFoundation)] static extern nint CFArrayGetValueAtIndex(nint array, nint index);
    [DllImport(CoreFoundation)] static extern byte CFStringGetCString(nint str, [Out] byte[] buffer, nint size, uint encoding);
    [DllImport(CoreFoundation)] static extern void CFRelease(nint value);
}
