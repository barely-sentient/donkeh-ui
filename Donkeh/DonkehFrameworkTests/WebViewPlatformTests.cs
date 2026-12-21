using System.Reflection;
using Donkeh.Hosting;
using Donkeh.Windowing;
using Silk.NET.Input;
using static Donkeh.UILab._;

namespace Donkeh.FrameworkTests;

/// <summary>
/// Regression tests for the CefSharp platform gate. CefSharp's .NETCore
/// packages ship native binaries for Windows only, so on macOS/Linux the
/// <c>webview</c> element must degrade to an empty box without ever loading
/// CefSharp natives — and the packaging must keep Windows CEF binaries out
/// of non-Windows builds. These tests run on whatever OS the suite runs on;
/// the platform-specific assertions branch on the same gate the code uses.
/// </summary>
public sealed class WebViewPlatformTests
{
    [Fact]
    public void WebViewIsSupportedOnlyWhereCefSharpShipsBinaries()
    {
        Assert.Equal(OperatingSystem.IsWindows(), WebViewHost.IsSupported);
    }

    [Fact]
    public void EnsureReturnsNullWithoutLoadingCefSharpOnUnsupportedPlatforms()
    {
        if (WebViewHost.IsSupported)
        {
            return;
        }

        using var host = new WebViewHost();
        var element = H("webview", new Donkeh.UILab.Props { Src = "https://example.com" });

        var controller = host.Ensure(
            element,
            new WebViewElementOptions("https://example.com", "", 100, 100),
            "webview-platform-test");

        Assert.Null(controller);
    }

    [Fact]
    public void DonkehWindowKeyPathDoesNotRequireCefSharpOnUnsupportedPlatforms()
    {
        if (WebViewHost.IsSupported)
        {
            return;
        }

        // DonkehWindow's key handler mentions CefSharp types for the webview
        // forwarding branch. On a platform whose output contains no
        // CefSharp.dll, JITting that method must still succeed whenever the
        // branch is not taken, or every keypress would crash a macOS app.
        var window = new DonkehWindow(new WindowSettings());
        var onKeyDown = typeof(DonkehWindow).GetMethod(
            "OnKeyDown",
            BindingFlags.Instance | BindingFlags.NonPublic,
            binder: null,
            types: [typeof(IKeyboard), typeof(Silk.NET.Input.Key), typeof(bool)],
            modifiers: null);

        Assert.NotNull(onKeyDown);

        var keyboard = DispatchProxy.Create<IKeyboard, StubKeyboard>();
        onKeyDown!.Invoke(window, [keyboard, Silk.NET.Input.Key.A, false]);
    }

    [Fact]
    public void PackagingKeepsWindowsCefBinariesOutOfNonWindowsBuilds()
    {
        var root = FindRepositoryRoot();

        if (root is null)
        {
            return;
        }

        foreach (var props in new[]
        {
            Path.Combine(root, "Donkeh", "Build", "Donkeh.props"),
            Path.Combine(root, "Donkeh", "Build", "Package", "Donkeh.Windowing.props")
        })
        {
            var text = File.ReadAllText(props);
            Assert.Contains("CefSharpBuildAction", text);
            Assert.Contains("NoAction", text);
            Assert.Contains("RuntimeIdentifier", text);
        }

        var hostSource = File.ReadAllText(Path.Combine(
            root, "Donkeh", "Windowing", "Source", "WebView", "WebViewHost.cs"));
        Assert.Contains("OperatingSystem.IsWindows()", hostSource);
    }

    private static string? FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);

        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Donkeh.sln")))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        return null;
    }

    /// <summary>An <see cref="IKeyboard"/> stub with nothing held or pressed.</summary>
    private class StubKeyboard : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            return targetMethod?.ReturnType == typeof(bool) ? false : null;
        }
    }
}
