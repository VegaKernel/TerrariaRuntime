using System;

namespace SDL3;

// The native dedicated server never opens an SDL window, clipboard or audio
// device. Reject these client code paths rather than pretending they worked.
internal static unsafe class SDL
{
    private static PlatformNotSupportedException Unsupported() => new("SDL is unavailable on the dedicated server.");
    public enum SDL_PixelFormat { SDL_PIXELFORMAT_ABGR8888 }
    public enum SDL_WindowFlags : ulong { SDL_WINDOW_RESIZABLE = 1, SDL_WINDOW_BORDERLESS = 2 }
    public enum SDL_MessageBoxButtonFlags : uint { SDL_MESSAGEBOX_BUTTON_RETURNKEY_DEFAULT = 1, SDL_MESSAGEBOX_BUTTON_ESCAPEKEY_DEFAULT = 2 }
    public enum SDL_MessageBoxFlags : uint { }
    public struct SDL_MessageBoxButtonData
    {
        public SDL_MessageBoxButtonFlags flags;
        public int buttonID;
        public byte* text;
    }
    public struct SDL_MessageBoxData
    {
        public SDL_MessageBoxFlags flags;
        public byte* message, title;
        public SDL_MessageBoxButtonData* buttons;
        public int numbuttons;
    }
    public static IntPtr SDL_CreateSurfaceFrom(int w, int h, SDL_PixelFormat f, IntPtr p, int pitch) => throw Unsupported();
    public static string SDL_GetError() => throw Unsupported();
    public static IntPtr SDL_IOFromFile(string p, string m) => throw Unsupported();
    public static bool SDL_SavePNG_IO(IntPtr a, IntPtr b, bool c) => throw Unsupported();
    public static void SDL_DestroySurface(IntPtr p) => throw Unsupported();
    public static string SDL_GetCurrentAudioDriver() => throw Unsupported();
    public static string SDL_GetCurrentVideoDriver() => throw Unsupported();
    public static bool SDL_ShowMessageBox(ref SDL_MessageBoxData d, out int id) => throw Unsupported();
    public static string SDL_GetClipboardText() => throw Unsupported();
    public static bool SDL_SetClipboardText(string text) => throw Unsupported();
    public static bool SDL_RaiseWindow(IntPtr p) => throw Unsupported();
    public static SDL_WindowFlags SDL_GetWindowFlags(IntPtr p) => throw Unsupported();
    public static bool SDL_SetWindowPosition(IntPtr p, int x, int y) => throw Unsupported();
    public static bool SDL_GetWindowPosition(IntPtr p, out int x, out int y) => throw Unsupported();
    public static bool SDL_GetWindowSize(IntPtr p, out int x, out int y) => throw Unsupported();
}
