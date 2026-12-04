using System;

namespace Microsoft.Xna.Framework.Input;

public static class TextInputEXT
{
    public static event Action<char> TextInput
    {
        add => throw new PlatformNotSupportedException("Client IME is unavailable on the dedicated server.");
        remove => throw new PlatformNotSupportedException("Client IME is unavailable on the dedicated server.");
    }
    public static void StartTextInput() => throw new PlatformNotSupportedException("Client IME is unavailable on the dedicated server.");
    public static void StopTextInput() => throw new PlatformNotSupportedException("Client IME is unavailable on the dedicated server.");
}
