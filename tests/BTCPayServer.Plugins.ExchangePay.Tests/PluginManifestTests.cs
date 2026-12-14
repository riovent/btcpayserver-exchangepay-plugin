using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using BTCPayServer.Abstractions.Contracts;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>
/// What BTCPay Server and its plugin directory read from the plugin before they run any of it: the
/// identifier, the name, the description, the version and the BTCPay Server versions it asks for. The
/// directory builds a release's manifest from exactly these values, and a signed release signs that
/// manifest.
/// </summary>
public class PluginManifestTests
{
    /// <summary>The only forms of a BTCPay Server condition the plugin directory reads a version range from.</summary>
    private static readonly Regex DirectoryCondition = new(
        @"^\s*>=\s*(?<min>\d+(?:\.\d+){0,3})\s*(?:&&\s*<=\s*(?<max>\d+(?:\.\d+){0,3})\s*)?$",
        RegexOptions.CultureInvariant);

    private static readonly ExchangePayPlugin Plugin = new();
    private static readonly Assembly PluginAssembly = typeof(ExchangePayPlugin).Assembly;

    [Fact]
    public void The_identifier_is_the_assembly_s_name_and_the_name_is_the_product()
    {
        // The directory ties the identifier to the plugin's entry at the first build, for good.
        Assert.Equal("BTCPayServer.Plugins.ExchangePay", Plugin.Identifier);
        Assert.Equal(PluginAssembly.GetName().Name, Plugin.Identifier);
        Assert.Equal("ExchangePay", Plugin.Name);
        Assert.False(Plugin.SystemPlugin);
    }

    [Fact]
    public void The_version_is_the_project_file_s_number_wherever_the_plugin_is_built()
    {
        // BTCPay Server takes the informational version when it is a plain version, and otherwise the
        // four-part assembly version. A commit id in it would make the two differ between a build inside
        // a git checkout and one outside.
        var informational = PluginAssembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion;
        Assert.Matches(@"^\d+\.\d+\.\d+$", informational);
        Assert.Equal(informational, Plugin.Version.ToString());

        var assembly = PluginAssembly.GetName().Version!;
        Assert.Equal(Plugin.Version, new Version(assembly.Major, assembly.Minor, assembly.Build));
        Assert.Equal(0, assembly.Revision);
    }

    [Fact]
    public void The_description_is_one_line_of_plain_characters()
    {
        var description = Plugin.Description;

        Assert.False(string.IsNullOrWhiteSpace(description));
        Assert.Equal(description.Trim(), description);
        // Letters, digits, punctuation and single spaces of the basic set only: every tool that writes
        // the manifest then writes the same bytes, which a signature over it needs.
        Assert.All(description, c => Assert.InRange(c, ' ', '~'));
        Assert.DoesNotContain("  ", description);
        Assert.DoesNotContain('\\', description);
        Assert.DoesNotContain('"', description);
    }

    [Fact]
    public void It_asks_for_the_BTCPay_Server_version_it_is_built_and_tested_with()
    {
        var dependency = Assert.Single(Plugin.Dependencies);
        Assert.Equal(nameof(BTCPayServer), dependency.Identifier);

        var condition = DirectoryCondition.Match(dependency.Condition);
        Assert.True(condition.Success, dependency.Condition);

        // The BTCPay Server this repository builds against and runs its tests with.
        var server = new BTCPayServerPlugin().Version;
        var tested = new Version(server.Major, server.Minor, server.Build);
        // The lowest version asked for is that one: nothing older was ever tried.
        Assert.Equal(tested, Version.Parse(condition.Groups["min"].Value));
        if (condition.Groups["max"].Success)
            Assert.True(Version.Parse(condition.Groups["max"].Value) >= tested, dependency.Condition);

        // BTCPay Server itself reads the condition the same way and accepts its own version.
        Assert.True(PluginManager.DependencyMet(dependency, new Dictionary<string, Version> { [nameof(BTCPayServer)] = server }));
        Assert.False(PluginManager.DependencyMet(dependency, new Dictionary<string, Version> { [nameof(BTCPayServer)] = new(tested.Major, tested.Minor - 1, 99) }));
    }

    [Fact]
    public void The_manifest_holds_these_six_values_and_nothing_else()
    {
        // BTCPay Server's packer writes the manifest file of a package this way.
        using var manifest = JsonDocument.Parse(JsonSerializer.Serialize<IBTCPayServerPlugin>(Plugin));
        var root = manifest.RootElement;

        Assert.Equal(["Identifier", "Name", "Version", "Description", "SystemPlugin", "Dependencies"],
            root.EnumerateObject().Select(p => p.Name));
        Assert.Equal(Plugin.Identifier, root.GetProperty("Identifier").GetString());
        Assert.Equal(Plugin.Name, root.GetProperty("Name").GetString());
        Assert.Equal(Plugin.Version.ToString(), root.GetProperty("Version").GetString());
        Assert.Equal(Plugin.Description, root.GetProperty("Description").GetString());
        Assert.False(root.GetProperty("SystemPlugin").GetBoolean());
        var dependency = Assert.Single(root.GetProperty("Dependencies").EnumerateArray());
        Assert.Equal(["Identifier", "Condition"], dependency.EnumerateObject().Select(p => p.Name));
        Assert.Equal(nameof(BTCPayServer), dependency.GetProperty("Identifier").GetString());
        Assert.Equal(Plugin.Dependencies[0].Condition, dependency.GetProperty("Condition").GetString());
    }
}
