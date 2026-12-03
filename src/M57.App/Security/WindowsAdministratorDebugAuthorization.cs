using System.ComponentModel;
using System.Diagnostics;
using System.Security;
using System.Security.Principal;
using M57.App.Localization;
using M57.Core.Engine;

namespace M57.App.Security;

/// <summary>Authorizes dedicated Debug using the effective Windows access token.</summary>
internal sealed class WindowsAdministratorDebugAuthorization : IDebugAuthorization
{
    public static WindowsAdministratorDebugAuthorization Instance { get; } = new();

    private WindowsAdministratorDebugAuthorization() { }

    public string? GetDenialReason()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            if (new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
                return null;
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or Win32Exception)
        {
            Trace.TraceWarning("Could not verify Windows Debug authorization: {0}", ex.Message);
        }

        return Loc.T("Debug.WindowsAdminRequired");
    }
}
