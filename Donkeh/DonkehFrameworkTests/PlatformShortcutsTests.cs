using Donkeh.Windowing;

namespace Donkeh.FrameworkTests;

/// <summary>
/// Regression tests for the macOS Command shortcut mapping. Every host
/// shortcut (copy, cut, paste, select-all) must listen to Command on macOS
/// and to Ctrl elsewhere; word-wise caret movement follows Option on macOS
/// and Ctrl elsewhere. The helpers take the OS explicitly so both mappings
/// are pinned on whichever platform runs the suite.
/// </summary>
public sealed class PlatformShortcutsTests
{
    [Fact]
    public void MacShortcutModifierIsCommandNotCtrl()
    {
        Assert.True(PlatformShortcuts.ShortcutHeld(control: false, meta: true, isMacOS: true));
        Assert.True(PlatformShortcuts.ShortcutHeld(control: true, meta: true, isMacOS: true));
        Assert.False(PlatformShortcuts.ShortcutHeld(control: true, meta: false, isMacOS: true));
        Assert.False(PlatformShortcuts.ShortcutHeld(control: false, meta: false, isMacOS: true));
    }

    [Fact]
    public void WindowsShortcutModifierIsCtrlNotCommand()
    {
        Assert.True(PlatformShortcuts.ShortcutHeld(control: true, meta: false, isMacOS: false));
        Assert.False(PlatformShortcuts.ShortcutHeld(control: false, meta: true, isMacOS: false));
    }

    [Fact]
    public void MacWordStepModifierIsOptionNotCtrl()
    {
        Assert.True(PlatformShortcuts.WordStepHeld(control: false, alt: true, isMacOS: true));
        Assert.False(PlatformShortcuts.WordStepHeld(control: true, alt: false, isMacOS: true));
    }

    [Fact]
    public void WindowsWordStepModifierIsCtrlNotOption()
    {
        Assert.True(PlatformShortcuts.WordStepHeld(control: true, alt: false, isMacOS: false));
        Assert.False(PlatformShortcuts.WordStepHeld(control: false, alt: true, isMacOS: false));
    }

    [Fact]
    public void MacDevToolsChordIsCommandOption()
    {
        Assert.True(PlatformShortcuts.DevToolsHeld(
            control: false, shift: false, alt: true, meta: true, isMacOS: true));
        Assert.False(PlatformShortcuts.DevToolsHeld(
            control: true, shift: true, alt: false, meta: false, isMacOS: true));
        Assert.False(PlatformShortcuts.DevToolsHeld(
            control: false, shift: true, alt: false, meta: true, isMacOS: true));
    }

    [Fact]
    public void WindowsDevToolsChordIsCtrlShift()
    {
        Assert.True(PlatformShortcuts.DevToolsHeld(
            control: true, shift: true, alt: false, meta: false, isMacOS: false));
        Assert.False(PlatformShortcuts.DevToolsHeld(
            control: false, shift: false, alt: true, meta: true, isMacOS: false));
    }

    [Fact]
    public void CopyChordUsesCommandOnMacAndCtrlElsewhere()
    {
        // The host copy gate is ShortcutHeld && key == C; pin the modifier
        // half for the exact ⌘C / Ctrl+C combinations a user presses.
        Assert.True(PlatformShortcuts.ShortcutHeld(control: false, meta: true, isMacOS: true));
        Assert.True(PlatformShortcuts.ShortcutHeld(control: true, meta: false, isMacOS: false));
        Assert.False(PlatformShortcuts.ShortcutHeld(control: false, meta: false, isMacOS: true));
        Assert.False(PlatformShortcuts.ShortcutHeld(control: false, meta: false, isMacOS: false));
    }
}
