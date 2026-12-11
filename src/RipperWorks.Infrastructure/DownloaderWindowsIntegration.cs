using Microsoft.Win32;
using RipperWorks.Core;

namespace RipperWorks.Infrastructure;


public sealed class NxmProtocolRegistration : INxmProtocolRegistration
{
    private const string KeyPath = @"Software\Classes\nxm";

    public void Register(string executablePath)
    {
        using var root = Registry.CurrentUser.CreateSubKey(KeyPath);
        root.SetValue("", "URL:Nexus Mods Protocol");
        root.SetValue("URL Protocol", "");
        using var icon = root.CreateSubKey("DefaultIcon");
        icon.SetValue("", $"\"{executablePath}\",0");
        using var command = root.CreateSubKey(@"shell\open\command");
        command.SetValue("", $"\"{executablePath}\" \"%1\"");
    }

    public void Unregister() =>
        Registry.CurrentUser.DeleteSubKeyTree(KeyPath, false);

    public bool IsRegistered(string executablePath)
    {
        using var key = Registry.CurrentUser.OpenSubKey(
            KeyPath + @"\shell\open\command");
        var command = key?.GetValue("") as string;
        return command?.Contains(
            executablePath,
            StringComparison.OrdinalIgnoreCase) == true;
    }
}
