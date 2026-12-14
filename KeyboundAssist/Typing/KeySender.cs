using System.Diagnostics;
using System.Runtime.InteropServices;

namespace KeyboundAssist.Typing;

// One key press: a physical key (Shift resolved through the game's keyboard layout), or a Unicode
// packet (Vk = VK_PACKET) for a character no plain or Shift key produces: AltGr symbols, accents
// behind dead keys, characters missing from the layout. Char is the character the press types.
public readonly record struct KeyStroke(ushort Vk, ushort Scan, bool Shift, char Char)
{
    public bool IsPacket => this.Vk == KeySender.VkPacket;
}

// Two ways to press a key:
// - Foreground: SendInput, real key presses (sessions 5–6). They go to the foreground window, so
//   only while the game is in front.
// - Background: the messages a real press produces (WM_KEYDOWN, the WM_CHAR TranslateMessage derives
//   from it, WM_KEYUP), sent straight to the game window, so typing goes on behind other windows and
//   no key ever reaches another program. A bare WM_CHAR is not enough in KTG (session 4): the
//   key-down is what activates the box.
// Esc is deliberately absent: it also means "Quit".
public static class KeySender
{
    public const ushort VkPacket = 0xE7;

    private const uint InputKeyboard = 1;
    private const uint KeyEventFKeyUp = 0x0002;
    private const uint KeyEventFUnicode = 0x0004;
    private const uint KeyEventFScanCode = 0x0008;
    private const uint MapVkToVsc = 0;
    private const uint WmKeyDown = 0x0100;
    private const uint WmKeyUp = 0x0101;
    private const uint WmChar = 0x0102;
    private const uint ToUnicodeKeepState = 0x4;
    private const ushort VkShift = 0x10;
    private const ushort VkLShift = 0xA0;
    private const ushort VkBack = 0x08;
    private const ushort VkReturn = 0x0D;

    private static readonly Dictionary<char, KeyStroke?> Resolved = new();
    private static nint resolvedLayout;
    private static nint window;

    public static KeyStroke Backspace { get; } = Make(VkBack, false, '\b');

    public static KeyStroke Enter { get; } = Make(VkReturn, false, '\r');

    private static KeyStroke ShiftKey { get; } = Make(VkShift, false, '\0');

    public static nint Window
    {
        get
        {
            if (window == 0)
                window = Process.GetCurrentProcess().MainWindowHandle;
            return window;
        }
    }

    public static bool GameFocused => Window != 0 && GetForegroundWindow() == Window;

    // Background messages go synchronously into the window procedure, so only from the thread that
    // owns the game window (the framework thread): from any other thread SendMessage would block on it.
    public static bool OnWindowThread => Window != 0 && GetWindowThreadProcessId(Window, 0) == GetCurrentThreadId();

    // Null only for characters that cannot be sent one at a time (emoji halves, control characters).
    // Call from the framework thread: the layout is the calling thread's (the game's).
    public static KeyStroke? Resolve(char c)
    {
        var layout = GetKeyboardLayout(0);
        if (layout != resolvedLayout)
        {
            Resolved.Clear();
            resolvedLayout = layout;
        }

        if (!Resolved.TryGetValue(c, out var k))
            Resolved[c] = k = ResolveOnLayout(c, layout);
        return k;
    }

    public static bool CanType(string text)
    {
        foreach (var c in text)
        {
            if (Resolve(c) is null)
                return false;
        }

        return true;
    }

    public static bool Down(KeyStroke k, bool background) => background ? MessageDown(k) : InputDown(k);

    // Release the way the key was pressed: a SendInput key-up also clears the system's key state.
    public static bool Up(KeyStroke k, bool background) => background ? MessageUp(k) : InputUp(k);

    private static KeyStroke? ResolveOnLayout(char c, nint layout)
    {
        if (char.IsSurrogate(c) || char.IsControl(c))
            return null;
        var r = VkKeyScanExW(c, layout);
        if (r != -1)
        {
            var vk = (ushort)(r & 0xFF);
            var shift = ((r >> 8) & 1) != 0;
            // Plain or Shift only (no Ctrl/Alt: AltGr would reach the game's keybinds), and not a dead
            // key, which waits for the next letter (AZERTY '^', US-International quotes).
            if (((r >> 8) & ~1) == 0 && !IsDeadKey(vk, shift, layout))
                return Make(vk, shift, c);
        }

        return new KeyStroke(VkPacket, c, false, c);
    }

    private static unsafe bool IsDeadKey(ushort vk, bool shift, nint layout)
    {
        Span<byte> state = stackalloc byte[256];
        state.Clear();
        if (shift)
        {
            state[VkShift] = 0x80;
            state[VkLShift] = 0x80;
        }

        Span<char> chars = stackalloc char[8];
        fixed (byte* s = state)
        fixed (char* buf = chars)
            return ToUnicodeEx(vk, MapVirtualKeyW(vk, MapVkToVsc), s, buf, chars.Length, ToUnicodeKeepState, layout) < 0;
    }

    private static KeyStroke Make(ushort vk, bool shift, char c) => new(vk, (ushort)MapVirtualKeyW(vk, MapVkToVsc), shift, c);

    private static bool InputDown(KeyStroke k)
    {
        Span<Input> inputs = stackalloc Input[2];
        var n = 0;
        if (k.Shift)
            inputs[n++] = Key(ShiftKey, up: false);
        inputs[n++] = Key(k, up: false);
        return Send(inputs[..n]);
    }

    private static bool InputUp(KeyStroke k)
    {
        Span<Input> inputs = stackalloc Input[2];
        var n = 0;
        inputs[n++] = Key(k, up: true);
        if (k.Shift)
            inputs[n++] = Key(ShiftKey, up: true);
        return Send(inputs[..n]);
    }

    // What the window procedure sees for a real press: Shift down, the key down, then its character
    // (TranslateMessage makes one for Backspace and Enter too). SendMessage skips the message loop, so
    // the game's own TranslateMessage cannot add a second, Shift-less character.
    private static bool MessageDown(KeyStroke k)
    {
        if (!OnWindowThread)
            return false;
        if (k.Shift)
            SendMessageW(Window, WmKeyDown, (nint)VkShift, DownParam(ShiftKey.Scan));
        var scan = k.IsPacket ? (ushort)0 : k.Scan;
        SendMessageW(Window, WmKeyDown, (nint)k.Vk, DownParam(scan));
        SendMessageW(Window, WmChar, (nint)k.Char, DownParam(scan));
        return true;
    }

    // Key-ups make no characters, so off the window thread (unload) they can simply be posted.
    private static bool MessageUp(KeyStroke k)
    {
        if (Window == 0)
            return false;
        var direct = OnWindowThread;
        Deliver(direct, WmKeyUp, (nint)k.Vk, UpParam(k.IsPacket ? (ushort)0 : k.Scan));
        if (k.Shift)
            Deliver(direct, WmKeyUp, (nint)VkShift, UpParam(ShiftKey.Scan));
        return true;
    }

    private static void Deliver(bool direct, uint msg, nint wParam, nint lParam)
    {
        if (direct)
            SendMessageW(Window, msg, wParam, lParam);
        else
            PostMessageW(Window, msg, wParam, lParam);
    }

    // Repeat count 1, scan code in bits 16–23; a key-up also sets "was down" (30) and "released" (31).
    private static nint DownParam(ushort scan) => (nint)(1u | ((uint)(scan & 0xFF) << 16));

    private static nint UpParam(ushort scan) => (nint)(1u | ((uint)(scan & 0xFF) << 16) | (1u << 30) | (1u << 31));

    private static Input Key(KeyStroke k, bool up) => new()
    {
        Type = InputKeyboard,
        Ki = new KeybdInput
        {
            // A packet carries its character in the scan field.
            Vk = k.IsPacket ? (ushort)0 : k.Vk,
            Scan = k.Scan,
            Flags = (k.IsPacket ? KeyEventFUnicode : KeyEventFScanCode) | (up ? KeyEventFKeyUp : 0),
        },
    };

    private static unsafe bool Send(Span<Input> inputs)
    {
        fixed (Input* p = inputs)
            return SendInput((uint)inputs.Length, p, sizeof(Input)) == inputs.Length;
    }

    // INPUT is 40 bytes on x64: type + padding + the 32-byte union (MOUSEINPUT is its largest member).
    [StructLayout(LayoutKind.Explicit, Size = 40)]
    private struct Input
    {
        [FieldOffset(0)]
        public uint Type;

        [FieldOffset(8)]
        public KeybdInput Ki;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KeybdInput
    {
        public ushort Vk;
        public ushort Scan;
        public uint Flags;
        public uint Time;
        public nint ExtraInfo;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern unsafe uint SendInput(uint count, Input* inputs, int size);

    [DllImport("user32.dll")]
    private static extern short VkKeyScanExW(char ch, nint layout);

    [DllImport("user32.dll")]
    private static extern uint MapVirtualKeyW(uint code, uint mapType);

    [DllImport("user32.dll")]
    private static extern unsafe int ToUnicodeEx(uint vk, uint scan, byte* keyState, char* buffer, int bufferSize, uint flags, nint layout);

    [DllImport("user32.dll")]
    private static extern nint GetKeyboardLayout(uint threadId);

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint window, nint processId);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll")]
    private static extern nint SendMessageW(nint window, uint msg, nint wParam, nint lParam);

    [DllImport("user32.dll")]
    private static extern bool PostMessageW(nint window, uint msg, nint wParam, nint lParam);
}
