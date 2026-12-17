using System.Reflection;
using System.Text.RegularExpressions;
using ExchangePay.Core;
using ExchangePay.Core.Exchanges;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>
/// Which part of the plugin may name which. The parts are the folders of the plugin's project, and each
/// has a namespace of its own:
/// <list type="bullet">
/// <item>the ground: <c>Configuration</c> and <c>Data</c>. They name no other part.</item>
/// <item>the use cases: <c>Services</c> and the three places where BTCPay Server calls into the plugin,
/// <c>Payments</c>, <c>Payouts</c> and <c>Rates</c>. They name the ground and each other.</item>
/// <item>the background work: <c>Hosting</c>. It names the use cases and the ground.</item>
/// <item>the pages: <c>Models</c>, then <c>Presenters</c>, then <c>Controllers</c>, then <c>Views</c>. Each
/// names the use cases, the ground and the ones before it in this line.</item>
/// </list>
/// Nothing names the part above it, and the pages and the background work do not name each other: what a
/// page needs from a worker it asks through an interface that <c>Services</c> owns. The library with the
/// exchanges and the rules, <c>ExchangePay.Core</c>, is a project of its own and names none of this.
/// The plugin in turn names no single exchange of the library: what holds for one exchange stands on that
/// exchange's descriptor, and the plugin reads it there.
/// <para>
/// Most of the tests read the source files. A type of another namespace can be named in C# only with a
/// <c>using</c> or with the namespace in front of it, and both stand in the text. One test reads the
/// compiled types as well.
/// </para>
/// </summary>
public sealed partial class ArchitectureTests
{
    private const string RootNamespace = "BTCPayServer.Plugins.ExchangePay";
    private const string ViewsNamespace = "AspNetCoreGeneratedDocument";

    private static readonly string[] Ground = ["Configuration", "Data"];
    private static readonly string[] UseCases = ["Services", "Payments", "Payouts", "Rates"];

    /// <summary>Every part of the plugin and the other parts it may name. Itself it may always name.</summary>
    private static readonly Dictionary<string, string[]> MayName = new(StringComparer.Ordinal)
    {
        ["Configuration"] = [],
        ["Data"] = [],
        ["Services"] = [.. Ground, .. UseCases],
        ["Payments"] = [.. Ground, .. UseCases],
        ["Payouts"] = [.. Ground, .. UseCases],
        ["Rates"] = [.. Ground, .. UseCases],
        ["Hosting"] = [.. Ground, .. UseCases],
        ["Models"] = [.. Ground, .. UseCases],
        ["Presenters"] = [.. Ground, .. UseCases, "Models"],
        ["Controllers"] = [.. Ground, .. UseCases, "Models", "Presenters"],
        ["Views"] = [.. Ground, .. UseCases, "Models", "Presenters", "Controllers"]
    };

    /// <summary>Folders of the project that hold no code of a part: what the build writes, and the assembly's attributes.</summary>
    private static readonly string[] NoPart = ["bin", "obj", "Properties"];

    /// <summary>The files beside the folders: where everything is put together, and the names every part shares.</summary>
    private static readonly string[] BesideTheParts = ["ExchangePayConstants.cs", "ExchangePayPlugin.cs", "_ViewImports.cshtml"];

    private sealed record SourceFile(string Part, string Path, string[] Lines);

    private static readonly Lazy<string> Project = new(() =>
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
        {
            if (File.Exists(System.IO.Path.Combine(folder.FullName, "ExchangePay.slnx")))
                return System.IO.Path.Combine(folder.FullName, "src", RootNamespace);
        }
        throw new Xunit.Sdk.XunitException($"No folder above {AppContext.BaseDirectory} holds ExchangePay.slnx.");
    });

    private static readonly Lazy<IReadOnlyList<SourceFile>> Sources = new(() =>
    [
        .. Directory.EnumerateDirectories(Project.Value)
            .Where(folder => !NoPart.Contains(System.IO.Path.GetFileName(folder)))
            .SelectMany(folder => Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
                .Where(IsSource)
                .Select(file => new SourceFile(System.IO.Path.GetFileName(folder), Relative(file), File.ReadAllLines(file))))
            .OrderBy(file => file.Path, StringComparer.Ordinal)
    ]);

    /// <summary>The types each part declares, by their names.</summary>
    private static readonly Lazy<IReadOnlyDictionary<string, HashSet<string>>> Declared = new(() =>
        MayName.Keys.ToDictionary(part => part, part => Sources.Value
            .Where(file => file.Part == part && file.Path.EndsWith(".cs", StringComparison.Ordinal))
            .SelectMany(file => file.Lines)
            .SelectMany(line => Declaration().Matches(line).Select(match => match.Groups[1].Value))
            .ToHashSet(StringComparer.Ordinal), StringComparer.Ordinal));

    private static bool IsSource(string file) =>
        file.EndsWith(".cs", StringComparison.Ordinal) || file.EndsWith(".cshtml", StringComparison.Ordinal);

    private static string Relative(string file) =>
        System.IO.Path.GetRelativePath(Project.Value, file).Replace('\\', '/');

    [GeneratedRegex(@"\b(?:class|struct|interface|enum|record)\s+([A-Z]\w*)")]
    private static partial Regex Declaration();

    /// <summary>A part named with the plugin's whole namespace in front: in a <c>using</c> of any kind, or in the middle of a line.</summary>
    [GeneratedRegex(@"BTCPayServer\.Plugins\.ExchangePay\.([A-Z]\w*)")]
    private static partial Regex NamedInFull();

    /// <summary>Two names with a dot between them that nothing stands in front of: a part and a type of it, when they are those.</summary>
    [GeneratedRegex(@"(?<![\w.])([A-Z]\w*)\.([A-Z]\w*)")]
    private static partial Regex NamedInShort();

    [GeneratedRegex(@"^\s*namespace\s+([\w.]+)")]
    private static partial Regex NamespaceOf();

    /// <summary>A using of the library: the first word of the namespace it names.</summary>
    [GeneratedRegex(@"^\s*(?:global\s+)?using\s+(?:static\s+)?(?:\w+\s*=\s*)?([A-Za-z_]\w*)[.;]")]
    private static partial Regex LibraryUsing();

    /// <summary>The parts a line of source names: comments count, a word in a comment that only reads like a type does not.</summary>
    private static IEnumerable<string> PartsNamedIn(string line)
    {
        foreach (Match match in NamedInFull().Matches(line))
        {
            if (MayName.ContainsKey(match.Groups[1].Value))
                yield return match.Groups[1].Value;
        }
        foreach (Match match in NamedInShort().Matches(line))
        {
            if (Declared.Value.TryGetValue(match.Groups[1].Value, out var types) && types.Contains(match.Groups[2].Value))
                yield return match.Groups[1].Value;
        }
    }

    public static TheoryData<string> Parts => [.. MayName.Keys];

    // ---------------------------------------------------------------------------------------------------
    // The parts
    // ---------------------------------------------------------------------------------------------------

    [Fact]
    public void Every_folder_of_the_plugin_is_a_part_with_a_place_in_the_order()
    {
        var folders = Directory.EnumerateDirectories(Project.Value)
            .Select(System.IO.Path.GetFileName)
            .Where(name => !NoPart.Contains(name))
            .Order(StringComparer.Ordinal);
        Assert.Equal(MayName.Keys.Order(StringComparer.Ordinal), folders);

        // And every part has code: a part without a file would hold its place for nothing.
        Assert.All(MayName.Keys, part => Assert.Contains(Sources.Value, file => file.Part == part));

        var beside = Directory.EnumerateFiles(Project.Value).Where(IsSource).Select(System.IO.Path.GetFileName).Order(StringComparer.Ordinal);
        Assert.Equal(BesideTheParts, beside);
    }

    [Fact]
    public void A_file_declares_the_namespace_of_the_folder_it_is_in()
    {
        var wrong = new List<string>();
        foreach (var file in Sources.Value.Where(file => file.Path.EndsWith(".cs", StringComparison.Ordinal)))
        {
            var declared = file.Lines.Select(line => NamespaceOf().Match(line)).Where(match => match.Success).Select(match => match.Groups[1].Value).ToList();
            var own = $"{RootNamespace}.{file.Part}";
            if (declared.Count != 1 || (declared[0] != own && !declared[0].StartsWith(own + ".", StringComparison.Ordinal)))
                wrong.Add($"{file.Path}: {(declared.Count == 0 ? "no namespace" : string.Join(", ", declared))}");
        }
        Assert.True(wrong.Count == 0, "Files whose namespace is not the one of their folder:\n" + string.Join("\n", wrong));
    }

    /// <summary>
    /// A command's arguments show in the process list to everybody on the machine. The script that brings
    /// a developer's database to a migration works with a connection string, and a connection string holds
    /// a password: the script hands it to the tools in their environment, where the one class of the
    /// tools' start project reads it, and never as an argument.
    /// </summary>
    [Fact]
    public void The_migrations_script_hands_no_connection_string_to_a_command_as_an_argument()
    {
        var root = System.IO.Path.GetFullPath(System.IO.Path.Combine(Project.Value, "..", ".."));
        var commands = File.ReadAllLines(System.IO.Path.Combine(root, "scripts", "migrations.sh"))
            .Where(line => !line.TrimStart().StartsWith('#'))
            .ToArray();
        Assert.Contains(commands, line => line.Contains("dotnet ef database update", StringComparison.Ordinal));
        Assert.DoesNotContain(commands, line => line.Contains("--connection", StringComparison.Ordinal));
        Assert.DoesNotContain(commands, line => line.Contains("dotnet ef", StringComparison.Ordinal) && line.Contains("EXCHANGEPAY_MIGRATIONS_DATABASE", StringComparison.Ordinal));
        Assert.Contains(commands, line => line.Trim() == "export EXCHANGEPAY_MIGRATIONS_DATABASE");
        var reader = File.ReadAllText(System.IO.Path.Combine(root, "tools", "ExchangePay.Migrations", "DesignTimeDatabase.cs"));
        Assert.Contains("\"EXCHANGEPAY_MIGRATIONS_DATABASE\"", reader, StringComparison.Ordinal);
    }

    [Fact]
    public void Nothing_brings_a_part_into_every_file_at_once()
    {
        // A global using, or one in the project file, would name a part for every file without standing in any.
        var global = Directory.EnumerateFiles(Project.Value, "*.cs", SearchOption.AllDirectories)
            .Where(file => !NoPart.Any(folder => Relative(file).StartsWith(folder + "/", StringComparison.Ordinal)))
            .Where(file => File.ReadLines(file).Any(line => line.TrimStart().StartsWith("global using", StringComparison.Ordinal)))
            .Select(Relative);
        Assert.Empty(global);

        var project = File.ReadAllText(System.IO.Path.Combine(Project.Value, RootNamespace + ".csproj"));
        Assert.DoesNotContain("<Using ", project, StringComparison.OrdinalIgnoreCase);

        // What every view gets without asking: the plugin's shared names and nothing of a part. A list of
        // imports further down is in the folder of the views, and is read there like any file of the views.
        var imports = File.ReadAllLines(System.IO.Path.Combine(Project.Value, "_ViewImports.cshtml"));
        Assert.Contains("@using " + RootNamespace, imports);
        Assert.Empty(imports.SelectMany(PartsNamedIn));
        var further = Directory.EnumerateFiles(Project.Value, "_ViewImports.cshtml", SearchOption.AllDirectories)
            .Select(Relative)
            .Where(file => file != "_ViewImports.cshtml" && !NoPart.Any(folder => file.StartsWith(folder + "/", StringComparison.Ordinal)))
            .ToList();
        Assert.All(further, file => Assert.StartsWith("Views/", file));
        Assert.All(further, file => Assert.Contains(Sources.Value, source => source.Part == "Views" && source.Path == file));
    }

    // ---------------------------------------------------------------------------------------------------
    // The direction
    // ---------------------------------------------------------------------------------------------------

    [Theory]
    [MemberData(nameof(Parts))]
    public void A_part_names_only_itself_and_the_parts_it_may(string part)
    {
        var allowed = MayName[part];
        var wrong = new List<string>();
        foreach (var file in Sources.Value.Where(file => file.Part == part))
        {
            for (var i = 0; i < file.Lines.Length; i++)
            {
                foreach (var named in PartsNamedIn(file.Lines[i]).Distinct())
                {
                    if (named != part && !allowed.Contains(named))
                        wrong.Add($"{file.Path}({i + 1}) names {named}: {file.Lines[i].Trim()}");
                }
            }
        }
        Assert.True(wrong.Count == 0,
            $"{part} may name {(allowed.Length == 0 ? "no other part" : string.Join(", ", allowed))}. These lines name another:\n" + string.Join("\n", wrong));
    }

    [Theory]
    // A using of every kind.
    [InlineData("using BTCPayServer.Plugins.ExchangePay.Hosting;", "Hosting")]
    [InlineData("using static BTCPayServer.Plugins.ExchangePay.Hosting.DepositWatcher;", "Hosting")]
    [InlineData("using Watcher = BTCPayServer.Plugins.ExchangePay.Hosting.DepositWatcher;", "Hosting")]
    [InlineData("global using BTCPayServer.Plugins.ExchangePay.Controllers;", "Controllers")]
    [InlineData("@using BTCPayServer.Plugins.ExchangePay.Presenters", "Presenters")]
    // A type with its namespace in front, in full or from the plugin's own namespace on.
    [InlineData("        var tick = BTCPayServer.Plugins.ExchangePay.Hosting.DepositWatcher.Tick;", "Hosting")]
    [InlineData("        var tick = Hosting.DepositWatcher.Tick;", "Hosting")]
    [InlineData("    public Services.DestinationState State { get; init; }", "Services")]
    [InlineData("        if (a == Data.SettlementStepKind.Sell && b is Models.DepositLists)", "Data,Models")]
    // A comment that points at a type names it too.
    [InlineData("/// lists the same deposits under <see cref=\"Models.DepositLists.Unfinished\"/>.", "Models")]
    // What names no part: the plugin's shared names, namespaces of others, a property that is called like a part.
    [InlineData("using BTCPayServer.Plugins.ExchangePay;", "")]
    [InlineData("        var name = BTCPayServer.Plugins.ExchangePay.ExchangePayConstants.PluginName;", "")]
    [InlineData("using Microsoft.Extensions.Hosting;", "")]
    [InlineData("    private Microsoft.Extensions.Hosting.BackgroundService? _service;", "")]
    [InlineData("        var entity = await Payments.AddPayment(data, searchTerms);", "")]
    [InlineData("    public IEnumerable<PayoutSendRowViewModel> Sendable => Payouts.Where(p => p.CanSend);", "")]
    [InlineData("        // DepositWatcher.LoadTargetsAsync does the same for the reads.", "")]
    public void The_reading_of_a_line_finds_the_parts_it_names(string line, string parts)
    {
        var expected = parts.Length == 0 ? [] : parts.Split(',');
        Assert.Equal(expected, PartsNamedIn(line).Distinct().Order(StringComparer.Ordinal));
    }

    [Fact]
    public void The_compiled_types_keep_the_direction_in_what_they_derive_from_take_hold_and_hand_out()
    {
        var plugin = typeof(ExchangePayPlugin).Assembly;
        var wrong = new SortedSet<string>(StringComparer.Ordinal);
        var parts = new HashSet<string>(StringComparer.Ordinal);
        foreach (var type in plugin.GetTypes())
        {
            if (PartOf(type) is not { } part)
                continue;
            parts.Add(part);
            foreach (var used in InTheSignatureOf(type).SelectMany(Unwrapped).Where(used => used.Assembly == plugin).Distinct())
            {
                if (PartOf(used) is { } other && other != part && !MayName[part].Contains(other))
                    wrong.Add($"{type.FullName} ({part}) names {used.FullName} ({other})");
            }
        }
        Assert.True(wrong.Count == 0, "Types that name a part they may not:\n" + string.Join("\n", wrong));
        // Every part was seen, the compiled views among them: the reading above did not pass for want of types.
        Assert.Equal(MayName.Keys.Order(StringComparer.Ordinal), parts.Order(StringComparer.Ordinal));
    }

    /// <summary>The part a compiled type belongs to; null for what stands beside the parts or is not the plugin's own.</summary>
    private static string? PartOf(Type type)
    {
        var name = type.Namespace;
        if (name == ViewsNamespace)
            return "Views";
        if (name is null || !name.StartsWith(RootNamespace + ".", StringComparison.Ordinal))
            return null;
        var part = name[(RootNamespace.Length + 1)..].Split('.')[0];
        return MayName.ContainsKey(part) ? part : null;
    }

    private static IEnumerable<Type> InTheSignatureOf(Type type)
    {
        const BindingFlags all = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
        if (type.BaseType is { } parent)
            yield return parent;
        foreach (var contract in type.GetInterfaces())
            yield return contract;
        foreach (var field in type.GetFields(all))
            yield return field.FieldType;
        foreach (var property in type.GetProperties(all))
            yield return property.PropertyType;
        foreach (var constructor in type.GetConstructors(all))
        {
            foreach (var parameter in constructor.GetParameters())
                yield return parameter.ParameterType;
        }
        foreach (var method in type.GetMethods(all))
        {
            yield return method.ReturnType;
            foreach (var parameter in method.GetParameters())
                yield return parameter.ParameterType;
        }
    }

    /// <summary>A type and the types it is made of: the element of an array, the arguments of a generic type.</summary>
    private static IEnumerable<Type> Unwrapped(Type type)
    {
        if (type.IsGenericParameter)
            yield break;
        if (type.HasElementType)
        {
            foreach (var inner in Unwrapped(type.GetElementType()!))
                yield return inner;
            yield break;
        }
        yield return type.IsGenericType ? type.GetGenericTypeDefinition() : type;
        if (!type.IsGenericType)
            yield break;
        foreach (var argument in type.GetGenericArguments())
        {
            foreach (var inner in Unwrapped(argument))
                yield return inner;
        }
    }

    // ---------------------------------------------------------------------------------------------------
    // What a part does not do
    // ---------------------------------------------------------------------------------------------------

    [Fact]
    public void A_page_never_holds_the_database_itself()
    {
        // Controllers, view models and views ask a service or a presenter; none of them opens the database.
        string[] pages = ["Models", "Controllers", "Views"];
        string[] database = ["ExchangePayDbContext", "IDbContextFactory"];
        var wrong = Sources.Value.Where(file => pages.Contains(file.Part))
            .SelectMany(file => file.Lines.Select((line, i) => (file.Path, Line: i + 1, Text: line)))
            .Where(line => database.Any(word => line.Text.Contains(word, StringComparison.Ordinal)))
            .Select(line => $"{line.Path}({line.Line}): {line.Text.Trim()}");
        Assert.Empty(wrong);
    }

    [Fact]
    public void A_presenter_only_reads()
    {
        // A presenter builds what a page shows. It reads the database and asks services; it writes nothing.
        string[] writes = ["SaveChanges", "ExecuteSql", "ExecuteUpdate", "ExecuteDelete"];
        var wrong = Sources.Value.Where(file => file.Part == "Presenters")
            .SelectMany(file => file.Lines.Select((line, i) => (file.Path, Line: i + 1, Text: line)))
            .Where(line => writes.Any(word => line.Text.Contains(word, StringComparison.Ordinal)))
            .Select(line => $"{line.Path}({line.Line}): {line.Text.Trim()}");
        Assert.Empty(wrong);
    }

    /// <summary>The classes that answer what the pages ask: their name ends in "Queries".</summary>
    private static bool AnswersQuestions(string name) => name.EndsWith("Queries", StringComparison.Ordinal);

    [Fact]
    public void A_class_of_queries_only_reads()
    {
        // What a page asks about what is stored is answered by a class of its own, which changes nothing:
        // it can be asked as often as a page is opened, and no decision hides in a list.
        string[] writes = ["SaveChanges", "ExecuteSql", "ExecuteUpdate", "ExecuteDelete"];
        var files = Sources.Value.Where(file => AnswersQuestions(Path.GetFileNameWithoutExtension(file.Path))).ToArray();
        Assert.Contains(files, file => Path.GetFileName(file.Path) == "DepositQueries.cs");
        var wrong = files
            .SelectMany(file => file.Lines.Select((line, i) => (file.Path, Line: i + 1, Text: line)))
            .Where(line => writes.Any(word => line.Text.Contains(word, StringComparison.Ordinal)))
            .Select(line => $"{line.Path}({line.Line}): {line.Text.Trim()}");
        Assert.Empty(wrong);
    }

    [Fact]
    public void A_class_of_queries_is_handed_nothing_it_could_write_through()
    {
        // It is built from the database and the clock. A service of the plugin in its constructor would be
        // a way to change something after all.
        var plugin = typeof(ExchangePayPlugin).Assembly;
        var queries = plugin.GetTypes().Where(type => PartOf(type) is not null && AnswersQuestions(type.Name)).ToArray();
        Assert.Contains(typeof(Services.DepositQueries), queries);
        var wrong = queries
            .SelectMany(type => type.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                .SelectMany(constructor => constructor.GetParameters())
                .SelectMany(parameter => Unwrapped(parameter.ParameterType))
                .Where(taken => taken.Assembly == plugin && PartOf(taken) is { } from && from != "Data")
                .Select(taken => $"{type.Name} takes {taken.Name}"))
            .Distinct();
        Assert.Empty(wrong);
    }

    [Fact]
    public void Whoever_reads_an_account_s_history_is_handed_its_marks_and_not_the_accounts()
    {
        // A read notes on the account that it went through or why it failed. That is all it needs of the
        // accounts, and what notes it is built from the database and the clock alone. The service that
        // connects, changes and deletes accounts is no part of a read.
        var plugin = typeof(ExchangePayPlugin).Assembly;
        static IEnumerable<Type> Taken(Type type) => type
            .GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
            .SelectMany(constructor => constructor.GetParameters())
            .SelectMany(parameter => Unwrapped(parameter.ParameterType));

        Assert.DoesNotContain(Taken(typeof(Services.AccountMarks)), taken => taken.Assembly == plugin && PartOf(taken) is { } from && from != "Data");
        Assert.Contains(typeof(Services.AccountMarks), Taken(typeof(Services.DepositReader)));
        Assert.DoesNotContain(typeof(Services.AccountService), Taken(typeof(Services.DepositReader)));
    }

    [Fact]
    public void A_service_with_one_kind_of_use_holds_an_account_s_client_as_that_kind()
    {
        // Reading deposits and paying payouts each need one kind of use of an exchange's client. Their
        // files hold a client only as that kind, so nothing in them can sell, or move funds, by a slip.
        var held = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Services/DepositReader.cs"] = "IDepositSource",
            ["Services/PayoutPlanner.cs"] = "IWithdrawals",
            ["Services/PayoutWithdrawals.cs"] = "IWithdrawals",
            ["Services/PayoutWithdrawals.Decisions.cs"] = "IWithdrawals",
            ["Services/GiftCardPayments.cs"] = "IGiftCards",
            ["Services/PayoutLateResults.cs"] = "IWithdrawals",
        };
        var wrong = new List<string>();
        foreach (var (path, kind) in held)
        {
            var file = Assert.Single(Sources.Value, source => source.Path == path);
            var code = file.Lines.Select(BeforeItsComment).ToArray();
            Assert.Contains(code, line => line.Contains($"{kind} client", StringComparison.Ordinal));
            for (var i = 0; i < code.Length; i++)
            {
                var line = code[i];
                var asked = line.Contains("clients.GetClient(", StringComparison.Ordinal);
                var asThatKind = line.Contains($"{kind} client = clients.GetClient(", StringComparison.Ordinal)
                    || line.TrimStart().StartsWith("client = clients.GetClient(", StringComparison.Ordinal);
                if (line.Contains("IExchangeClient", StringComparison.Ordinal) || (asked && !asThatKind))
                    wrong.Add($"{path}({i + 1}): {line.Trim()}");
            }
        }
        Assert.Empty(wrong);
    }

    [Fact]
    public void The_library_of_the_exchanges_knows_only_the_runtime()
    {
        // ExchangePay.Core holds the exchanges, the matching and the rules. It knows no BTCPay Server, no
        // web framework and no database. Its project refers to nothing, so a file of it that named one of
        // those would not compile there; its own tests read the assembly it becomes.
        var library = System.IO.Path.Combine(Project.Value, "..", "ExchangePay.Core");
        var project = File.ReadAllText(System.IO.Path.Combine(library, "ExchangePay.Core.csproj"));
        Assert.Contains("<Project Sdk=\"Microsoft.NET.Sdk\">", project);
        Assert.DoesNotContain("Reference", project.Replace("InternalsVisibleTo", "", StringComparison.Ordinal), StringComparison.Ordinal);
        Assert.DoesNotContain("<Using ", project, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<Compile ", project, StringComparison.OrdinalIgnoreCase);

        // The plugin compiles the library's files into its own assembly. There they could name the plugin,
        // and the library's own project would say nothing: the plugin's files are not part of it.
        var files = Directory.EnumerateFiles(library, "*.cs", SearchOption.AllDirectories)
            .Where(file => !NoPart.Any(folder => System.IO.Path.GetRelativePath(library, file).Replace('\\', '/').StartsWith(folder + "/", StringComparison.Ordinal)))
            .ToList();
        Assert.True(files.Count > 50, $"Only {files.Count} files of the library were found.");
        var wrong = files
            .SelectMany(file => File.ReadLines(file).Select((line, i) => (File: System.IO.Path.GetRelativePath(library, file), Line: i + 1, Text: line)))
            .Where(line => line.Text.Contains("BTCPayServer", StringComparison.Ordinal) || LibraryUsing().Match(line.Text) is { Success: true } named
                && named.Groups[1].Value is not ("System" or "ExchangePay"))
            .Select(line => $"{line.File}({line.Line}): {line.Text.Trim()}");
        Assert.Empty(wrong);

        var plugin = typeof(ExchangePayPlugin).Assembly;
        var compiled = plugin.GetTypes().Where(type => type.Namespace is { } name && (name == "ExchangePay.Core" || name.StartsWith("ExchangePay.Core.", StringComparison.Ordinal))).ToList();
        Assert.Contains(typeof(ExchangeKind), compiled);
        var reaching = compiled
            .SelectMany(type => InTheSignatureOf(type).SelectMany(Unwrapped)
                .Where(used => used.Assembly == plugin && used.Namespace is { } name && name.StartsWith(RootNamespace, StringComparison.Ordinal))
                .Select(used => $"{type.FullName} names {used.FullName}"))
            .Distinct();
        Assert.Empty(reaching);
    }

    // ---------------------------------------------------------------------------------------------------
    // What a service asks of a worker
    // ---------------------------------------------------------------------------------------------------

    [Fact]
    public void A_service_takes_no_worker_and_no_page_in_its_constructor()
    {
        // The same as the direction above, said for the one place where it matters most: what is handed to
        // a service when the server builds it.
        var plugin = typeof(ExchangePayPlugin).Assembly;
        string[] outside = ["Hosting", "Models", "Presenters", "Controllers", "Views"];
        var wrong = plugin.GetTypes()
            .Where(type => PartOf(type) is { } part && UseCases.Contains(part))
            .SelectMany(type => type.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                .SelectMany(constructor => constructor.GetParameters())
                .SelectMany(parameter => Unwrapped(parameter.ParameterType))
                .Where(taken => taken.Assembly == plugin && PartOf(taken) is { } from && outside.Contains(from))
                .Select(taken => $"{type.Name} takes {taken.Name}"))
            .Distinct();
        Assert.Empty(wrong);
    }

    // ---------------------------------------------------------------------------------------------------
    // The exchanges
    // ---------------------------------------------------------------------------------------------------

    /// <summary>Every source file of the plugin: the files of the parts and the ones beside them.</summary>
    private static readonly Lazy<IReadOnlyList<SourceFile>> EverySource = new(() =>
    [
        .. Sources.Value,
        .. Directory.EnumerateFiles(Project.Value).Where(IsSource)
            .Select(file => new SourceFile("", Relative(file), File.ReadAllLines(file)))
            .OrderBy(file => file.Path, StringComparer.Ordinal)
    ]);

    /// <summary>
    /// A name an exchange goes by, as a word of its own and in any case: its id, its member of
    /// <see cref="ExchangeKind"/>, the name it is shown under and the first word of that name.
    /// </summary>
    private static readonly Lazy<Regex> ExchangeName = new(() =>
    {
        var names = ExchangeRegistry.All
            .SelectMany(exchange => new[] { exchange.Id, exchange.Kind.ToString(), exchange.DisplayName, exchange.DisplayName.Split(' ')[0] })
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(name => name.Length)
            .Select(Regex.Escape);
        return new Regex($@"(?<![\w.])(?:{string.Join('|', names)})(?!\w)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    });

    /// <summary>One exchange named in code: a member of <see cref="ExchangeKind"/>, or the namespace of one exchange in the library.</summary>
    private static readonly Lazy<Regex> ExchangeInCode = new(() =>
        new Regex($@"\b(?:ExchangeKind|Exchanges)\.(?:{string.Join('|', Enum.GetNames<ExchangeKind>())})\b", RegexOptions.CultureInvariant));

    /// <summary>The mark that opens and closes a raw text.</summary>
    [GeneratedRegex("\"{3,}")]
    private static partial Regex RawQuote();

    /// <summary>A text between quotes on one line.</summary>
    [GeneratedRegex(@"""(?:[^""\\]|\\.)*""")]
    private static partial Regex Quoted();

    /// <summary>A comment of a page: Razor's, HTML's, and the one of a style or a script.</summary>
    [GeneratedRegex(@"@\*.*?\*@|<!--.*?-->|/\*.*?\*/", RegexOptions.Singleline)]
    private static partial Regex PageComment();

    /// <summary>A line of C# up to the comment that ends it. Two slashes inside a text are no comment.</summary>
    private static string BeforeItsComment(string line)
    {
        var quoted = false;
        for (var i = 0; i < line.Length - 1; i++)
        {
            if (line[i] == '"')
            {
                var escaped = i > 0 && line[i - 1] == '\\';
                var character = i > 0 && line[i - 1] == '\'' && line[i + 1] == '\'';
                if (!escaped && !character)
                    quoted = !quoted;
            }
            else if (!quoted && line[i] == '/' && line[i + 1] == '/')
                return line[..i];
        }
        return line;
    }

    /// <summary>
    /// Where a file names one exchange, with the number of the line. C# names an exchange by its member of
    /// <see cref="ExchangeKind"/>, by the namespace of its client, or by one of its names in a text between
    /// quotes. A page names it by any of these, and by one of its names anywhere on the page. A comment
    /// names nothing, and neither does a member that only happens to be called like an exchange.
    /// </summary>
    private static IEnumerable<(int Line, string Name)> ExchangesNamedIn(string path, IReadOnlyList<string> lines)
    {
        if (path.EndsWith(".cshtml", StringComparison.Ordinal))
        {
            // A comment over several lines leaves its lines empty, so that every line keeps its number.
            var page = PageComment().Replace(string.Join('\n', lines), comment => new string('\n', comment.Value.Count(c => c == '\n'))).Split('\n');
            for (var i = 0; i < page.Length; i++)
            {
                if (page[i].TrimStart().StartsWith("//", StringComparison.Ordinal))
                    continue;
                foreach (var match in ExchangeInCode.Value.Matches(page[i]).Concat(ExchangeName.Value.Matches(page[i])))
                    yield return (i + 1, match.Value);
            }
            yield break;
        }

        var raw = false;
        for (var i = 0; i < lines.Count; i++)
        {
            // Inside a raw text the whole line is text. A line that opens or closes one is read as text too.
            var code = raw ? "" : BeforeItsComment(lines[i]);
            var marks = RawQuote().Matches(raw ? lines[i] : code).Count;
            var text = raw || marks > 0 ? lines[i] : string.Join(' ', Quoted().Matches(code).Select(match => match.Value));
            if (marks % 2 == 1)
                raw = !raw;
            foreach (var match in ExchangeInCode.Value.Matches(code).Concat(ExchangeName.Value.Matches(text)))
                yield return (i + 1, match.Value);
        }
    }

    [Fact]
    public void No_code_and_no_page_of_the_plugin_names_one_exchange()
    {
        // What holds for one exchange stands on that exchange's descriptor in the library, and the plugin
        // reads it there for whichever exchange an account is at. A rule that a page or a service ties to
        // one exchange holds only as long as everyone remembers that it is there.
        var named = EverySource.Value
            .SelectMany(file => ExchangesNamedIn(file.Path, file.Lines).Select(at => $"{file.Path}({at.Line}) names {at.Name}: {file.Lines[at.Line - 1].Trim()}"))
            .ToList();
        Assert.True(named.Count == 0, "These lines name one exchange:\n" + string.Join("\n", named));

        // The reading had the files to read: the ones of every part, pages among them, and the ones beside the parts.
        Assert.Equal(MayName.Keys.Order(StringComparer.Ordinal), EverySource.Value.Select(file => file.Part).Where(part => part.Length > 0).Distinct().Order(StringComparer.Ordinal));
        Assert.Contains(EverySource.Value, file => file.Path == "ExchangePayPlugin.cs");
        Assert.Contains(EverySource.Value, file => file.Path == "Views/ExchangePay/EditAccount.cshtml");
        // And the names to look for: every exchange of the library has some.
        Assert.All(ExchangeRegistry.All, exchange =>
        {
            Assert.Matches(ExchangeName.Value, $"\"{exchange.Id}\"");
            Assert.Matches(ExchangeName.Value, exchange.DisplayName);
            Assert.Matches(ExchangeInCode.Value, $"ExchangeKind.{exchange.Kind}");
        });
    }

    [Theory]
    // By its member of the list of exchanges, and by the namespace of its client.
    [InlineData("A.cs", "        if (descriptor.Kind == ExchangeKind.Kraken)", "ExchangeKind.Kraken")]
    [InlineData("A.cs", "using ExchangePay.Core.Exchanges.Coinbase;", "Exchanges.Coinbase")]
    [InlineData("A.cshtml", "@if (Model.Kind == ExchangeKind.Okx) { <p>Asked.</p> }", "ExchangeKind.Okx")]
    // By a name in a text of the code: the id or the name it is shown under, in any case.
    [InlineData("A.cs", "        var wants = string.Equals(descriptor.Id, \"kraken\", StringComparison.OrdinalIgnoreCase);", "kraken")]
    [InlineData("A.cs", "        return $\"Coinbase asks {name} for a second factor.\";", "Coinbase")]
    [InlineData("A.cs", "        var text = @\"Sent to WHITEBIT\";", "WHITEBIT")]
    [InlineData("A.cs", "        Add(\"Crypto.com Exchange\"); // the name it is shown under", "Crypto.com Exchange")]
    [InlineData("A.cs", "        var address = \"https://example.org/kucoin\";", "kucoin")]
    // By a name anywhere on a page.
    [InlineData("A.cshtml", "<div class=\"form-text\">Coinbase can ask for a second factor.</div>", "Coinbase")]
    [InlineData("A.cshtml", "@if (Model.Exchange == \"gate\") { }", "gate")]
    // What names no exchange: a comment, a word that only holds a name, a member that is called like one.
    [InlineData("A.cs", "        // Kraken tells the markets by country.", "")]
    [InlineData("A.cs", "    /// <summary>What \"kraken\" means to the server.</summary>", "")]
    [InlineData("A.cs", "        var source = prefix + id; // \"binance\" is the server's own", "")]
    [InlineData("A.cs", "        var gate = new SemaphoreSlim(1); Gate.Wait(); var quote = '\"'; // Bybit", "")]
    [InlineData("A.cs", "        Log(\"The gateway of the bitgetter answered.\");", "")]
    [InlineData("A.cs", "        var all = ExchangeRegistry.All; var kind = account.Exchange; var own = Overrides.Exchanges.Count;", "")]
    [InlineData("A.cshtml", "@* Kraken's form *@ <input id=\"Country\" name=\"Country\" />", "")]
    [InlineData("A.cshtml", "<!-- Coinbase --> <span>@Model.ExchangeName</span>", "")]
    [InlineData("A.cshtml", "    // OKX and Bitget", "")]
    public void The_reading_of_a_line_finds_the_exchange_it_names(string file, string line, string named)
    {
        string[] expected = named.Length == 0 ? [] : [named];
        Assert.Equal(expected, ExchangesNamedIn(file, [line]).Select(at => at.Name));
    }

    [Fact]
    public void The_reading_follows_a_text_and_a_comment_over_several_lines()
    {
        string[] code =
        [
            "var sql = \"\"\"",
            "    select 1 -- what Bitstamp sent, see https://example.org // and Bitget",
            "    \"\"\";",
            "var next = 1; // Bybit",
            "var last = \"okx\";"
        ];
        Assert.Equal([(2, "Bitstamp"), (2, "Bitget"), (5, "okx")], ExchangesNamedIn("A.cs", code));

        string[] page =
        [
            "<style>",
            "/* Kraken",
            "   Coinbase */",
            "</style>",
            "@*",
            " OKX",
            "*@",
            "<p>Bybit</p>"
        ];
        Assert.Equal([(8, "Bybit")], ExchangesNamedIn("A.cshtml", page));
    }

    [Fact]
    public void No_compiled_type_of_a_part_takes_holds_or_hands_out_a_type_of_one_exchange()
    {
        var plugin = typeof(ExchangePayPlugin).Assembly;
        var wrong = plugin.GetTypes()
            .Where(type => PartOf(type) is not null)
            .SelectMany(type => InTheSignatureOf(type).SelectMany(Unwrapped)
                .Where(OfOneExchange)
                .Select(used => $"{type.FullName} names {used.FullName}"))
            .Distinct()
            .ToList();
        Assert.True(wrong.Count == 0, "Types that name a type of one exchange:\n" + string.Join("\n", wrong));
        // The types of the single exchanges are there to be found: the library is compiled into the plugin.
        Assert.Contains(plugin.GetTypes(), OfOneExchange);
    }

    /// <summary>True for a type the library keeps in the namespace of one exchange.</summary>
    private static bool OfOneExchange(Type type) =>
        type.Namespace is { } name && name.StartsWith("ExchangePay.Core.Exchanges.", StringComparison.Ordinal);
}
