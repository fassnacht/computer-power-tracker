using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Cpt.Tests;

/// <summary>
/// Ticket #13: pins the cross-platform safety contract of the Windows service wiring in
/// <c>Program.cs</c> (<c>builder.Services.AddWindowsService()</c>): the extension is
/// CONTEXT-AWARE — it registers the SCM-driven <c>WindowsServiceLifetime</c> only when the
/// process is hosted by the Service Control Manager. Outside a service context — any console
/// run on any OS, including CI — it must register NOTHING, so the default ConsoleLifetime
/// (Ctrl+C / SIGTERM graceful shutdown) stays in effect and console behavior is unchanged.
/// Deterministic on every CI OS: on Linux/macOS <c>OperatingSystem.IsWindows()</c> is false;
/// on the Windows runner the test host's parent process is the dotnet test host, not
/// <c>services</c> — so <c>IsWindowsService()</c> is false there too.
/// </summary>
public class WindowsServiceWiringTests
{
    [Fact]
    public void AddWindowsService_OutsideServiceContext_RegistersNoHostLifetime()
    {
        var services = new ServiceCollection();

        services.AddWindowsService();

        // The load-bearing claim of the Program.cs wiring: no lifetime registration happens
        // outside a service context — the host keeps the ConsoleLifetime the builder
        // registered (signals keep driving the graceful shutdown). A future package version
        // that registers unconditionally would fail here, not surprise a deployment.
        Assert.DoesNotContain(services, descriptor => descriptor.ServiceType == typeof(IHostLifetime));
    }
}
