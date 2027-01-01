using System;
using System.Runtime.InteropServices;
using Dalamud.Bindings.ImGui;

namespace Emptor.GameData;

/// <summary>
/// Real Windows keystroke messages to the game window. Nothing done from managed
/// FFXIVClientStructs code (SetText, InsertText, input callbacks, RunSearch)
/// makes the market-board search actually run — only genuine typed input does.
/// SendMessage to the game's own window is processed synchronously by the game
/// thread (which is where we call it from), so there is no deadlock.
/// </summary>
public static class Keyboard
{
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint SendMessageW(nint hWnd, uint msg, nint wParam, nint lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern short VkKeyScanW(char ch);

    private const uint WM_KEYDOWN = 0x0100;
    private const uint WM_KEYUP = 0x0101;
    private const uint WM_CHAR = 0x0102;
    private const int VK_BACK = 0x08;
    private const int VK_RETURN = 0x0D;

    // FindWindowW("FFXIVGAME", null) matches ANY window of that class — with two
    // clients running it can resolve to the wrong process, so keystrokes land in
    // a window Emptor never interacted with while the one it's watching stays
    // empty. Dalamud already knows exactly which HWND this plugin instance is
    // injected into.
    public static nint GameWindow => Plugin.PluginInterface.UiBuilder.WindowHandlePtr;

    public static bool Available => GameWindow != 0;

    public static void TypeChar(char c) => Press(VkKeyScanW(c) & 0xFF, c);

    public static void TypeString(string s)
    {
        foreach (var c in s)
            TypeChar(c);
    }

    public static void Backspace(int count)
    {
        for (var i = 0; i < count; i++)
            Press(VK_BACK, VK_BACK);
    }

    /// <summary>Real Enter keystroke — submits a text field.</summary>
    public static void Enter() => Press(VK_RETURN, VK_RETURN);

    private static void Press(int vk, int character)
    {
        var hwnd = GameWindow;
        if (hwnd == 0)
            return;
        LetGameTakeKeys();
        SendMessageW(hwnd, WM_KEYDOWN, vk, 0);
        SendMessageW(hwnd, WM_CHAR, character, 0);
        SendMessageW(hwnd, WM_KEYUP, vk, 0);
    }

    /// <summary>
    /// While a Dalamud text box is being edited (the /xlplugins search, any plugin's),
    /// Dalamud takes every key message sent to the game window and types it there. It
    /// decides by this flag, so clear it before sending. It is left cleared because the
    /// game may handle the key later in the same frame; ImGui sets it again when it
    /// draws the frame, so the player's text box stays focused and keeps their typing.
    /// </summary>
    private static void LetGameTakeKeys()
    {
        if (!ImGui.GetCurrentContext().IsNull)
            ImGui.GetIO().WantTextInput = false;
    }
}
