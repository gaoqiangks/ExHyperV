using System.Text.Json;
using ExHyperV.Services;

// Use the actual settings and identity code without reading or writing the user's settings.
internal static class Program
{
    private static readonly Guid Removed = Guid.Parse("aaaaaaaa-1111-4111-8111-111111111111");
    private static readonly Guid Replacement = Guid.Parse("bbbbbbbb-2222-4222-8222-222222222222");
    private static readonly Guid Other = Guid.Parse("cccccccc-3333-4333-8333-333333333333");

    private static int Main()
    {
        try
        {
            Run("new, legacy and malformed settings never opt in to starting VMs", () =>
            {
                Require(!new AutoConnectOptions().StartVmOnAutoConnect, "New settings must default to running VMs only.");
                var legacy = AutoConnectOptions.Parse("""{"Enabled":true,"VmName":"Legacy VM"}""");
                Require(!legacy.StartVmOnAutoConnect && legacy.StartupTargets().Single().Name == "Legacy VM",
                    "Legacy auto-connect must keep its target without granting permission to start it.");
                foreach (string value in new[] { "null", "1", "\"true\"", "{}", "[]" })
                {
                    var settings = AutoConnectOptions.Parse($$"""{"StartVmOnAutoConnect":{{value}},"VirtualMachines":[{"Name":"Selected","Enabled":true}]}""");
                    Require(!settings.StartVmOnAutoConnect && settings.StartupTargets().Single().Name == "Selected",
                        $"Invalid value {value} must not start a VM or discard the selection.");
                }
            });
            Run("toggling automatic startup preserves selected and unselected VMs", () =>
            {
                var settings = AutoConnectOptions.Parse("""{"VirtualMachines":[{"Name":"Selected","Enabled":true},{"Name":"Manual","Enabled":false}]}""");
                Require(!settings.StartVmOnAutoConnect, "Existing VM selections must not imply automatic startup.");
                foreach (bool enabled in new[] { true, false })
                {
                    settings.StartVmOnAutoConnect = enabled;
                    settings = RoundTrip(settings);
                    Require(settings.StartVmOnAutoConnect == enabled, "Automatic startup preference did not round-trip.");
                    Require(settings.VirtualMachines is { Count: 2 } && settings.StartupTargets().Single().Name == "Selected",
                        "Changing automatic startup changed the VM selection.");
                }
            });
            Run("running-only mode skips every non-running state without waiting", () =>
            {
                var settings = new AutoConnectOptions();
                for (int state = 0; state <= ushort.MaxValue; state++)
                {
                    var expected = state == 2 ? AutoConnectAction.Connect : AutoConnectAction.Skip;
                    if (settings.GetStartupAction((ushort)state, startRequested: false) != expected)
                        throw new InvalidOperationException($"Expected {expected} for state {state}.");
                }
            });
            Run("opt-in mode requests at most one start and waits for running", () =>
            {
                var settings = AutoConnectOptions.Parse("""{"StartVmOnAutoConnect":true}""");
                foreach (ushort state in new ushort[] { 3, 6, 32769, 32779, 32783 })
                {
                    Require(settings.GetStartupAction(state, false) == AutoConnectAction.Start, $"Expected start for state {state}.");
                    Require(settings.GetStartupAction(state, true) == AutoConnectAction.Wait, $"Repeated start for state {state}.");
                }
                foreach (ushort state in new ushort[] { 0, 4, 9, 10, 32768, 32770 })
                    Require(settings.GetStartupAction(state, false) == AutoConnectAction.Wait, $"Expected wait for state {state}.");
                Require(settings.GetStartupAction(2, false) == AutoConnectAction.Connect
                    && settings.GetStartupAction(2, true) == AutoConnectAction.Connect, "A running VM should always connect.");
            });
            Run("GUID lookup never falls back to a reused display name", () =>
            {
                foreach (string id in new[] { Removed.ToString("D").ToUpperInvariant(), Removed.ToString("B"), Removed.ToString("N") })
                {
                    var target = Target(id, "Renamed or reused VM");
                    RequirePredicate(AutoConnectTargetIdentity.QueryPredicate(target), "Name", Removed.ToString("D"));
                }
                foreach (string invalid in new[] { "invalid-guid", "old VM ID", "{broken}", Guid.Empty.ToString("D") })
                    Throws<ArgumentException>(() => AutoConnectTargetIdentity.QueryPredicate(Target(invalid, "Still-existing name")));
            });
            Run("legacy name lookup escapes WQL and binds to a stable GUID", () =>
            {
                var legacy = Target("", "O'Brien\\VM");
                RequirePredicate(AutoConnectTargetIdentity.QueryPredicate(legacy), "ElementName", "O\\'Brien\\\\VM");
                foreach (bool enabled in new[] { false, true })
                {
                    legacy.Enabled = enabled;
                    var bound = AutoConnectTargetIdentity.Bind(legacy, Removed.ToString("B").ToUpperInvariant(), "Current name");
                    Require(!ReferenceEquals(bound, legacy), "Binding must not mutate the saved legacy target.");
                    Require(bound.Id == Removed.ToString("D") && bound.Name == "Current name" && bound.Enabled == enabled,
                        "Bound target must use the returned identity and preserve the user's selection.");
                    Require(legacy.Id == "" && legacy.Name == "O'Brien\\VM", "Original legacy target changed.");
                    RequirePredicate(AutoConnectTargetIdentity.QueryPredicate(bound), "Name", Removed.ToString("D"));
                }
            });
            Run("remove renamed or duplicate GUID entries without deleting a same-name replacement", () =>
            {
                var replacement = Target(Replacement.ToString("D"), "Kubuntu2404QQ");
                var settings = new AutoConnectOptions
                {
                    Enabled = true,
                    VirtualMachines = [Target(Removed.ToString("B").ToUpperInvariant(), "Old name"),
                        Target(Removed.ToString("N"), "Another stale name"), replacement]
                };
                Require(settings.RemoveMissingTarget(Target(Removed.ToString("D"), "Different observed name")), "Missing ID was not removed.");
                Require(settings.VirtualMachines is { Count: 1 } && ReferenceEquals(settings.VirtualMachines[0], replacement),
                    "Removal must match normalized GUIDs, never the reused display name.");
                Require(settings.Enabled && settings.StartupTargets().Single().Id == Replacement.ToString("D"), "Replacement selection changed.");
            });
            Run("last removal remains explicitly empty after JSON round-trip", () =>
            {
                var settings = new AutoConnectOptions
                {
                    Enabled = true,
                    VmName = "Kubuntu2404QQ",
                    VirtualMachines = [Target(Removed.ToString("D"), "Kubuntu2404QQ")]
                };
                Require(settings.RemoveMissingTarget(Target(Removed.ToString("D"), "Kubuntu2404QQ")), "Last target was not removed.");
                var restored = RoundTrip(settings);
                Require(restored.VirtualMachines is { Count: 0 } && !restored.Enabled && restored.StartupTargets().Count == 0,
                    "An empty current-format list must not revive the legacy VmName target.");
                restored.VmName = "A former legacy target";
                restored.Enabled = true;
                Require(restored.StartupTargets().Count == 0, "An explicit empty list must override legacy fields even if they are later enabled.");
            });
            Run("legacy configuration is removed only by its name-only identity", () =>
            {
                var settings = new AutoConnectOptions { Enabled = true, VmName = "Legacy VM" };
                string original = JsonSerializer.Serialize(settings);
                Require(!settings.RemoveMissingTarget(Target(Removed.ToString("D"), "Legacy VM")),
                    "A GUID-based deletion must not claim a name-only target.");
                Require(!settings.RemoveMissingTarget(Target("", "Different VM")) && JsonSerializer.Serialize(settings) == original,
                    "An unrelated deletion changed the legacy settings.");
                Require(settings.RemoveMissingTarget(Target("", "Legacy VM")), "Matching legacy target was not removed.");
                Require(RoundTrip(settings).VirtualMachines is { Count: 0 } && settings.StartupTargets().Count == 0 && !settings.Enabled,
                    "Removed legacy settings must become an explicit empty list.");
            });
            Run("name-only deletion cannot remove GUID-backed targets with the same name", () =>
            {
                var identified = Target(Replacement.ToString("D"), "Shared name");
                var settings = new AutoConnectOptions { Enabled = true, VirtualMachines = [identified, Target("", "Shared name")] };
                Require(settings.RemoveMissingTarget(Target("", "Shared name")), "Legacy list entry was not removed.");
                Require(settings.VirtualMachines is { Count: 1 } && ReferenceEquals(settings.VirtualMachines[0], identified),
                    "Name-only deletion must leave ID-backed targets intact.");
            });
            Run("cleanup preserves unrelated settings and disabled targets", () =>
            {
                var settings = Fixture();
                string before = OtherPreferences(settings);
                var disabled = Target(Other.ToString("D"), "Manual connection only", false);
                settings.VirtualMachines = [Target(Removed.ToString("D"), "Missing VM"), disabled];
                Require(settings.RemoveMissingTarget(Target(Removed.ToString("D"), "Missing VM")), "Missing target was not removed.");
                Require(settings.VirtualMachines is { Count: 1 } && ReferenceEquals(settings.VirtualMachines[0], disabled)
                    && !settings.Enabled && settings.StartupTargets().Count == 0, "Disabled target selection or global enable state is wrong.");
                Require(OtherPreferences(settings) == before, "Cleanup overwrote unrelated control-bar, redirection or login preferences.");
                string after = JsonSerializer.Serialize(settings);
                Require(!settings.RemoveMissingTarget(Target(Removed.ToString("D"), "Missing VM"))
                    && JsonSerializer.Serialize(settings) == after, "Repeated cleanup must be an unchanged no-op.");
                Require(OtherPreferences(RoundTrip(settings)) == before, "Preferences changed after serialization.");
            });
            Run("unknown IDs cannot remove or rewrite any saved target", () =>
            {
                var settings = Fixture();
                settings.VirtualMachines = [Target(Other.ToString("D"), "Same name"), Target("", "Same name")];
                string before = JsonSerializer.Serialize(settings);
                Require(!settings.RemoveMissingTarget(Target(Removed.ToString("D"), "Same name"))
                    && JsonSerializer.Serialize(settings) == before, "An unknown GUID must not fall back to matching names.");
            });
            Console.WriteLine("PASS all automatic-connection target regressions");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("FAIL " + ex.Message);
            return 1;
        }
    }

    private static StartupVmOption Target(string id, string name, bool enabled = true) => new() { Id = id, Name = name, Enabled = enabled };
    private static AutoConnectOptions RoundTrip(AutoConnectOptions settings) => AutoConnectOptions.Parse(JsonSerializer.Serialize(settings));
    private static AutoConnectOptions Fixture() => new()
    {
        Enabled = true,
        VmName = "Legacy fallback",
        OpenMainWhenConnected = false,
        PreferEnhancedSession = false,
        RedirectClipboard = false,
        RedirectDrives = false,
        DefaultVmManagementPage = false,
        WindowMode = "FullScreen",
        CloseMainAfterConnect = false,
        ConsoleToolbarPosition = "Right",
        ConsoleToolbarBackground = "#06053A",
        ConsoleToolbarName = new() { Enabled = true, Pattern = "^Windows11(.+)$", Replacement = "$1", Aliases = new() { [Other.ToString("D")] = "Other VM" } },
        PasswordlessAutoLogin = true,
        PasswordlessAutoLoginByVm = new() { [Removed.ToString("D")] = true, [Other.ToString("D")] = false }
    };
    private static string OtherPreferences(AutoConnectOptions settings)
    {
        var node = JsonSerializer.SerializeToNode(settings)!.AsObject();
        node.Remove(nameof(AutoConnectOptions.Enabled));
        node.Remove(nameof(AutoConnectOptions.VirtualMachines));
        return node.ToJsonString();
    }
    private static void RequirePredicate(string predicate, string property, string escapedValue)
    {
        int separator = predicate.IndexOf('=');
        Require(separator >= 0 && predicate[..separator].Trim() == property
            && predicate[(separator + 1)..].Trim() == "'" + escapedValue + "'", "Incorrect identity predicate: " + predicate);
    }
    private static void Throws<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new InvalidOperationException("Expected " + typeof(T).Name);
    }
    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
    private static void Run(string name, Action test)
    {
        test();
        Console.WriteLine("PASS " + name);
    }
}
