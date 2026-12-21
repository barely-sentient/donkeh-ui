namespace Donkeh.Windowing;

/// <summary>
/// Decides which physical modifier acts as the platform shortcut key.
/// </summary>
/// <remarks>
/// <para>
/// Desktop conventions differ by OS: Windows and Linux text fields use Ctrl
/// for copy, cut, paste and select-all, while macOS reserves Ctrl for other
/// meanings and uses Command (the Super key in Silk.NET) for the same
/// operations. Word-wise caret movement likewise follows Ctrl on Windows but
/// Option (Alt) on macOS. Routing every host shortcut through these helpers
/// keeps ⌘C/⌘V/⌘X/⌘A working on macOS without changing Windows behaviour.
/// </para>
/// <para>
/// The helpers take the already-read modifier state plus an explicit
/// <c>isMacOS</c> flag so the mapping can be unit-tested on any OS; callers
/// pass <see cref="OperatingSystem.IsMacOS()"/>.
/// </para>
/// </remarks>
internal static class PlatformShortcuts
{
    /// <summary>
    /// Gets whether the platform shortcut modifier is held: Command on
    /// macOS, Ctrl everywhere else.
    /// </summary>
    /// <param name="control">Whether Ctrl (left or right) is held.</param>
    /// <param name="meta">Whether Super/Command (left or right) is held.</param>
    /// <param name="isMacOS">Whether the host is macOS.</param>
    /// <returns><see langword="true"/> when the shortcut modifier is held.</returns>
    public static bool ShortcutHeld(bool control, bool meta, bool isMacOS)
    {
        return isMacOS ? meta : control;
    }

    /// <summary>
    /// Gets whether the word-step modifier is held for caret movement and
    /// word deletion: Option (Alt) on macOS, Ctrl everywhere else.
    /// </summary>
    /// <param name="control">Whether Ctrl (left or right) is held.</param>
    /// <param name="alt">Whether Alt/Option (left or right) is held.</param>
    /// <param name="isMacOS">Whether the host is macOS.</param>
    /// <returns><see langword="true"/> when word steps should be used.</returns>
    public static bool WordStepHeld(bool control, bool alt, bool isMacOS)
    {
        return isMacOS ? alt : control;
    }

    /// <summary>
    /// Gets whether the developer-tools chord is held: ⌘Option+I on macOS
    /// (matching the browsers), Ctrl+Shift+I everywhere else.
    /// </summary>
    /// <param name="control">Whether Ctrl is held.</param>
    /// <param name="shift">Whether Shift is held.</param>
    /// <param name="alt">Whether Alt/Option is held.</param>
    /// <param name="meta">Whether Super/Command is held.</param>
    /// <param name="isMacOS">Whether the host is macOS.</param>
    /// <returns><see langword="true"/> when the devtools chord is held.</returns>
    public static bool DevToolsHeld(bool control, bool shift, bool alt, bool meta, bool isMacOS)
    {
        return isMacOS ? meta && alt : control && shift;
    }
}
