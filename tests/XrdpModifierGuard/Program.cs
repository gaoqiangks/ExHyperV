using ExHyperV.Tools;

// Exercise the actual key filter without installing a hook or connecting a VM.
foreach (var ctrl in new[] { Keys.LControlKey, Keys.RControlKey })
{
    if (!XrdpModifierGuard.IsInitialControl(ctrl, _ => false))
        throw new Exception($"Missed initial {ctrl}");

    foreach (var held in new[] { Keys.ControlKey, Keys.Menu, Keys.ShiftKey, Keys.LWin, Keys.RWin })
        if (XrdpModifierGuard.IsInitialControl(ctrl, key => key == held))
            throw new Exception($"Unexpected reset with {held} already held");
}

for (int vk = 0; vk <= 255; ++vk)
{
    var key = (Keys)vk;
    if (key is Keys.LControlKey or Keys.RControlKey) continue;
    if (XrdpModifierGuard.IsInitialControl(key, _ => throw new Exception("Unrelated key queried modifier state")))
        throw new Exception($"Unexpected reset on {key}");
}
Console.WriteLine("PASS xrdp initial Ctrl, held modifiers, repeat and unrelated keys");

namespace ExHyperV.Services
{
    internal static class AutoConnectLog
    {
        public static void Write(string message) => throw new Exception(message);
    }
}
