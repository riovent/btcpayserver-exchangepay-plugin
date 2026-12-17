using System.Text.RegularExpressions;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>
/// A rule stands in one place. When two files carry the same method word for word, a change to the rule
/// has to be made twice, and the day it is made once the two places disagree without anyone seeing it.
/// These tests read the source of the plugin and of the library and fail when a method is written out a
/// second time, or when the form in which an amount is written as plain digits stands anywhere but in
/// its one home.
/// <para>
/// One kind of method may repeat: a method that only passes its question on, as
/// <c>Find(string? value) => ListWords.Named(All, value)</c> does. It holds no rule of its own; the rule
/// is where the question goes. What the Entity Framework Core tools write is not read either: they write
/// the whole model into every migration, and a released migration is never edited.
/// </para>
/// <para>
/// And two exchanges may lay an answer out alike. How an exchange's answer is laid out is that exchange's
/// fact and no rule the two share: the day one of them changes its answer, only its own reader changes.
/// Those few are listed by name in <see cref="AlikeByChance"/>, and a test holds the list to exactly that.
/// </para>
/// </summary>
public sealed partial class ArchitectureTests
{
    /// <summary>The two projects that are shipped: the plugin and the library with the exchanges.</summary>
    private static readonly string[] ShippedProjects = [RootNamespace, "ExchangePay.Core"];

    /// <summary>Written by the Entity Framework Core tools and never edited once released.</summary>
    private const string WrittenByTools = RootNamespace + "/Data/Migrations/";

    /// <summary>One method of a source file: where it stands, and its text without white space, comments and accessibility.</summary>
    internal sealed record Method(string File, int Line, string Name, string Text, bool PassesOn);

    /// <summary>Every source file of the two shipped projects, by its path from the folder that holds them.</summary>
    private static readonly Lazy<IReadOnlyList<(string Path, string Text)>> Shipped = new(() =>
    {
        var root = System.IO.Path.GetFullPath(System.IO.Path.Combine(Project.Value, ".."));
        return
        [
            .. ShippedProjects
                .SelectMany(project => Directory.EnumerateFiles(System.IO.Path.Combine(root, project), "*", SearchOption.AllDirectories))
                .Where(IsSource)
                .Select(file => (Path: System.IO.Path.GetRelativePath(root, file).Replace('\\', '/'), File: file))
                .Where(file => !file.Path.Split('/').Any(folder => folder is "bin" or "obj"))
                .OrderBy(file => file.Path, StringComparer.Ordinal)
                .Select(file => (file.Path, File.ReadAllText(file.File)))
        ];
    });

    private static readonly Lazy<IReadOnlyList<Method>> ShippedMethods = new(() =>
    [
        .. Shipped.Value
            .Where(file => file.Path.EndsWith(".cs", StringComparison.Ordinal) && !file.Path.StartsWith(WrittenByTools, StringComparison.Ordinal))
            .SelectMany(file => MethodsOf(file.Path, file.Text))
    ]);

    /// <summary>
    /// The start of a method: at least one modifier, a type, a name and an opening bracket. A type, a
    /// field, an event and an operator start with a modifier too and are none.
    /// </summary>
    [GeneratedRegex(@"^[ \t]*(?>(?:(?:public|private|protected|internal|static|async|override|sealed|virtual|abstract|partial)[ \t]+)+)(?!class\b|struct\b|record\b|interface\b|enum\b|readonly\b|const\b|event\b|implicit\b|explicit\b|delegate\b|operator\b)[\w<>\[\]?,.() \t]+?[ \t]+(\w+)[ \t]*(?:<[^>(]*>)?\(")]
    private static partial Regex MethodStart();

    /// <summary>
    /// A body that is one call with plain names for its arguments, where an argument may itself be such a
    /// call: the question is passed on and nothing is decided here. No operator, no condition, no text
    /// and no number stands in it.
    /// </summary>
    [GeneratedRegex("=> (?:await )?" + Call + @"\((?:" + NameOrCall + "(?:, " + NameOrCall + @")*)?\);$")]
    private static partial Regex PassOn();

    /// <summary>A plain name: a word that is no number and none of the words that are values themselves.</summary>
    private const string PlainName = @"(?!(?:true|false|null|default)\b)[A-Za-z_]\w*";

    /// <summary>What is called: a name, with the names in front of it that say where it is.</summary>
    private const string Call = PlainName + @"(?:\." + PlainName + ")*";

    private const string NameOrCall = "(?:" + Call + @"\((?:" + PlainName + "(?:, " + PlainName + @")*)?\)|" + PlainName + ")";

    /// <summary>
    /// Methods of two exchanges that read alike because the two exchanges lay an answer out alike. Each is
    /// its exchange's own answer to a question the shared base asks.
    /// </summary>
    private static readonly (string Name, string[] Files)[] AlikeByChance =
    [
        // Both answer an error as an object with "code" and "msg".
        ("ReadError", ["ExchangePay.Core/Exchanges/Binance/BinanceClient.cs", "ExchangePay.Core/Exchanges/KuCoin/KuCoinClient.cs"])
    ];

    /// <summary>The file of one exchange in the library: the folder is the exchange.</summary>
    [GeneratedRegex(@"^ExchangePay\.Core/Exchanges/(\w+)/\w+\.cs$")]
    private static partial Regex OfOneExchange();

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhiteSpace();

    [GeneratedRegex(@"^(?:(?:public|private|protected|internal) )+")]
    private static partial Regex Accessibility();

    /// <summary>The form of a number with all its digits and no exponent: a zero, a point and a row of optional places.</summary>
    [GeneratedRegex("\"0\\.#{6,}")]
    private static partial Regex PlainNumberForm();

    /// <summary>
    /// A C# text twice, each as long as the text itself, so that a place in one is the same place in the
    /// other and in the file. In the first, comments are written as spaces. In the second, the texts and
    /// characters between quotes are spaces as well, so that a bracket or a semicolon in it is one of the
    /// code. Line ends stay in both.
    /// </summary>
    internal static (string Code, string Shape) Layers(string text)
    {
        var code = text.ToCharArray();
        var shape = text.ToCharArray();
        var at = 0;
        ReadCode(closing: 0);
        return (new string(code), new string(shape));

        static void Blank(char[] layer, int from, int to)
        {
            for (var i = from; i < to && i < layer.Length; i++)
            {
                if (layer[i] is not ('\n' or '\r'))
                    layer[i] = ' ';
            }
        }

        bool Next(char c) => at + 1 < text.Length && text[at + 1] == c;

        bool FirstOnItsLine()
        {
            for (var i = at - 1; i >= 0 && text[i] != '\n'; i--)
            {
                if (!char.IsWhiteSpace(text[i]))
                    return false;
            }
            return true;
        }

        // Reads code to the end of the text or, in a hole of an interpolated text, to the bracket that ends the hole.
        void ReadCode(int closing)
        {
            var depth = 0;
            while (at < text.Length)
            {
                var c = text[at];
                var start = at;
                if ((c == '/' && Next('/')) || (c == '#' && FirstOnItsLine()))
                {
                    while (at < text.Length && text[at] != '\n')
                        at++;
                    Blank(code, start, at);
                    Blank(shape, start, at);
                }
                else if (c == '/' && Next('*'))
                {
                    var end = text.IndexOf("*/", at + 2, StringComparison.Ordinal);
                    at = end < 0 ? text.Length : end + 2;
                    Blank(code, start, at);
                    Blank(shape, start, at);
                }
                else if (c == '\'')
                {
                    at++;
                    while (at < text.Length && text[at] != '\'')
                        at += text[at] == '\\' ? 2 : 1;
                    at = Math.Min(at + 1, text.Length);
                    Blank(shape, start + 1, at - 1);
                }
                else if (c is '"' or '@' or '$' && TryReadText())
                {
                    Blank(shape, start, at);
                }
                else if (closing > 0 && c == '}' && depth == 0)
                {
                    return;
                }
                else
                {
                    if (closing > 0 && c == '{')
                        depth++;
                    else if (closing > 0 && c == '}')
                        depth--;
                    at++;
                }
            }
        }

        // A text between quotes, of any kind: plain, verbatim, raw, interpolated. False when none starts here.
        bool TryReadText()
        {
            var p = at;
            var dollars = 0;
            var verbatim = false;
            while (p < text.Length && text[p] is '$' or '@')
            {
                if (text[p] == '$')
                    dollars++;
                else
                    verbatim = true;
                p++;
            }
            if (p >= text.Length || text[p] != '"')
                return false;
            var quotes = 0;
            while (p + quotes < text.Length && text[p + quotes] == '"')
                quotes++;
            var raw = !verbatim && quotes >= 3;
            at = raw ? p + quotes : p + 1;
            while (at < text.Length)
            {
                var c = text[at];
                if (c == '"')
                {
                    var run = 0;
                    while (at + run < text.Length && text[at + run] == '"')
                        run++;
                    if (raw)
                    {
                        at += run;
                        if (run >= quotes)
                            return true;
                    }
                    else if (verbatim && run >= 2)
                    {
                        // Two quotes are one quote of the text.
                        at += 2;
                    }
                    else
                    {
                        at++;
                        return true;
                    }
                }
                else if (c == '\\' && !raw && !verbatim)
                {
                    at += 2;
                }
                else if (dollars > 0 && c == '{')
                {
                    var run = 0;
                    while (at + run < text.Length && text[at + run] == '{')
                        run++;
                    at += run;
                    // A hole opens with as many brackets as the text has dollar signs; in a text that is
                    // not raw, two brackets are one bracket of the text.
                    var hole = raw ? run >= dollars : run % 2 == 1;
                    if (hole)
                    {
                        ReadCode(closing: raw ? dollars : 1);
                        at = Math.Min(at + (raw ? dollars : 1), text.Length);
                    }
                }
                else
                {
                    at++;
                }
            }
            return true;
        }
    }

    /// <summary>The methods a C# file declares with a body. A method inside another is part of the outer one.</summary>
    internal static IReadOnlyList<Method> MethodsOf(string path, string text)
    {
        var (code, shape) = Layers(text);
        var methods = new List<Method>();
        var line = 1;
        var at = 0;
        while (at < shape.Length)
        {
            var lineEnd = shape.IndexOf('\n', at);
            if (lineEnd < 0)
                lineEnd = shape.Length;
            var start = MethodStart().Match(shape, at, lineEnd - at);
            if (!start.Success)
            {
                at = lineEnd + 1;
                line++;
                continue;
            }
            var (end, body) = EndOf(shape, at);
            if (body)
            {
                var written = Accessibility().Replace(WhiteSpace().Replace(code[at..end], " ").Trim(), "");
                methods.Add(new Method(path, line, start.Groups[1].Value, written, PassOn().IsMatch(written)));
            }
            // On with the line after the method's last one.
            var next = shape.IndexOf('\n', Math.Max(end - 1, at));
            next = next < 0 ? shape.Length : next + 1;
            line += shape.AsSpan(at, next - at).Count('\n');
            at = next;
        }
        return methods;
    }

    /// <summary>Where a declaration that starts at a place ends, and whether it has a body: a block, or an expression after an arrow.</summary>
    private static (int End, bool Body) EndOf(string shape, int from)
    {
        var depth = 0;
        var block = false;
        var arrow = false;
        for (var i = from; i < shape.Length; i++)
        {
            switch (shape[i])
            {
                case '{' when depth == 0 && !arrow:
                    block = true;
                    depth++;
                    break;
                case '(' or '[' or '{':
                    depth++;
                    break;
                case '}' when depth == 1 && block:
                    return (i + 1, true);
                case ')' or ']' or '}':
                    depth--;
                    break;
                case '=' when depth == 0 && i + 1 < shape.Length && shape[i + 1] == '>':
                    arrow = true;
                    break;
                case ';' when depth == 0:
                    return (i + 1, arrow);
            }
        }
        return (shape.Length, block || arrow);
    }

    /// <summary>The methods that are written out more than once, each with every place it stands.</summary>
    private static IEnumerable<IReadOnlyList<Method>> RepeatedIn(IEnumerable<Method> methods) =>
        methods.Where(method => !method.PassesOn)
            .GroupBy(method => method.Text, StringComparer.Ordinal)
            .Where(group => group.Count() > 1)
            .Select(group => (IReadOnlyList<Method>)[.. group]);

    private static string Described(IReadOnlyList<Method> places) =>
        $"{places[0].Name}: {string.Join(", ", places.Select(method => $"{method.File}:{method.Line}"))}";

    private static IEnumerable<string> Repeats(IEnumerable<Method> methods) =>
        RepeatedIn(methods).Select(Described).Order(StringComparer.Ordinal);

    private static bool Is(IReadOnlyList<Method> places, (string Name, string[] Files) listed) =>
        places.All(method => method.Name == listed.Name)
        && places.Select(method => method.File).Order(StringComparer.Ordinal).SequenceEqual(listed.Files.Order(StringComparer.Ordinal), StringComparer.Ordinal);

    // ---------------------------------------------------------------------------------------------------
    // What the shipped source holds
    // ---------------------------------------------------------------------------------------------------

    [Fact]
    public void No_method_is_written_out_twice()
    {
        // Enough is read for the answer to mean something: both projects, and methods of every kind.
        Assert.All(ShippedProjects, project => Assert.Contains(ShippedMethods.Value, method => method.File.StartsWith(project + "/", StringComparison.Ordinal)));
        Assert.True(ShippedMethods.Value.Count > 1500, $"Only {ShippedMethods.Value.Count} methods were read.");
        Assert.Contains(ShippedMethods.Value, method => method.PassesOn);
        Assert.Contains(ShippedMethods.Value, method => method is { Name: "Plain", File: "ExchangePay.Core/Digits.cs", PassesOn: false });

        var repeats = RepeatedIn(ShippedMethods.Value)
            .Where(places => !AlikeByChance.Any(listed => Is(places, listed)))
            .Select(Described).Order(StringComparer.Ordinal).ToList();
        Assert.True(repeats.Count == 0, "Written out more than once:\n" + string.Join("\n", repeats));
    }

    [Fact]
    public void What_reads_alike_by_chance_is_the_answer_of_two_exchanges_and_nothing_else()
    {
        var repeated = RepeatedIn(ShippedMethods.Value).ToList();
        Assert.All(AlikeByChance, listed =>
        {
            // Files of different exchanges, one each.
            var exchanges = listed.Files.Select(file => OfOneExchange().Match(file)).ToList();
            Assert.All(exchanges, exchange => Assert.True(exchange.Success, $"{listed.Name}: not the file of one exchange."));
            Assert.True(exchanges.Count > 1 && exchanges.Select(exchange => exchange.Groups[1].Value).Distinct(StringComparer.Ordinal).Count() == exchanges.Count,
                $"{listed.Name}: listed for one exchange twice.");
            // Still alike today, in exactly these files: the list names nothing that is gone.
            var places = Assert.Single(repeated, places => Is(places, listed));
            // Each is its exchange's answer to a question the shared base asks.
            Assert.All(places, method => Assert.StartsWith("override ", method.Text, StringComparison.Ordinal));
        });
    }

    /// <summary>
    /// A lock on a name is a number to the database, and two names with one number are one lock. Every
    /// name gets its number in <c>NamedLocks</c>, 64 bits wide. The database's own hash of a text is 32 bits
    /// wide and was used for some of the locks: a second place that turns names into numbers is a second
    /// width, and a name written out in SQL is a name nobody finds.
    /// </summary>
    [Fact]
    public void A_lock_on_a_name_gets_its_number_in_one_place()
    {
        var written = Shipped.Value
            .Where(file => file.Path.EndsWith(".cs", StringComparison.Ordinal) && !file.Path.StartsWith(WrittenByTools, StringComparison.Ordinal))
            .ToList();
        Assert.DoesNotContain(written, file => file.Text.Contains("hashtext", StringComparison.OrdinalIgnoreCase));
        // The turn of an account is taken on a connection of its own, so it sends its own statement. Its
        // number is the one place's all the same.
        Assert.Equal([RootNamespace + "/Services/AccountTurn.cs", RootNamespace + "/Services/NamedLocks.cs"],
            written.Where(file => AdvisoryLock().IsMatch(file.Text)).Select(file => file.Path));
        Assert.Contains("NamedLocks.Id(", written.Single(file => file.Path == RootNamespace + "/Services/AccountTurn.cs").Text);
        Assert.DoesNotContain("SHA256", written.Single(file => file.Path == RootNamespace + "/Services/AccountTurn.cs").Text);
    }

    [GeneratedRegex(@"pg_(try_)?advisory", RegexOptions.IgnoreCase)]
    private static partial Regex AdvisoryLock();

    [Fact]
    public void The_form_of_a_plain_number_stands_in_one_file()
    {
        Assert.Contains(Shipped.Value, file => file.Path.EndsWith(".cshtml", StringComparison.Ordinal));
        Assert.Equal(["ExchangePay.Core/Digits.cs"], Shipped.Value.Where(file => PlainNumberForm().IsMatch(file.Text)).Select(file => file.Path));
    }

    [Theory]
    [InlineData("amount.ToString(\"0.############################\", culture)", true)]
    [InlineData("amount.ToString(\"0.##################\", culture)", true)]
    [InlineData("amount.ToString(\"0.######\")", true)]
    [InlineData("amount.ToString(\"0.##\")", false)]
    [InlineData("amount.ToString(\"N2\")", false)]
    [InlineData("Digits.Plain(amount)", false)]
    public void A_form_with_many_optional_places_is_the_plain_one(string source, bool plain) =>
        Assert.Equal(plain, PlainNumberForm().IsMatch(source));

    // ---------------------------------------------------------------------------------------------------
    // The reading itself
    // ---------------------------------------------------------------------------------------------------

    private const string OneRule = """
        namespace A;

        public static class First
        {
            /// <summary>A number that is more than nothing.</summary>
            private static decimal? Positive(decimal? value) => value is > 0 ? value : null;
        }
        """;

    [Theory]
    // The same words.
    [InlineData("private static decimal? Positive(decimal? value) => value is > 0 ? value : null;", true)]
    // Who may call it does not make it another method.
    [InlineData("protected internal static decimal? Positive(decimal? value) => value is > 0 ? value : null;", true)]
    [InlineData("static decimal? Positive(decimal? value) => value is > 0 ? value : null;", true)]
    // Neither does where the lines break, or a comment.
    [InlineData("public static decimal? Positive(decimal? value) =>\n        // more than nothing\n        value is > 0\n            ? value /* else */ : null;", true)]
    [InlineData("public static decimal?   Positive(decimal?\tvalue)   =>   value is > 0 ? value : null;   // the same", true)]
    // Another name, another answer, another question: another method.
    [InlineData("private static decimal? AboveZero(decimal? value) => value is > 0 ? value : null;", false)]
    [InlineData("private static decimal? Positive(decimal? value) => value is >= 0 ? value : null;", false)]
    [InlineData("private static decimal? Positive(decimal value) => value is > 0 ? value : null;", false)]
    [InlineData("private static decimal? Positive(decimal? value) { return value is > 0 ? value : null; }", false)]
    // A text is part of the words.
    [InlineData("private static string Positive(decimal? value) => value is > 0 ? \"yes\" : \"no\";", false)]
    public void A_method_two_files_hold_is_found(string method, bool repeated)
    {
        var second = MethodsOf("Second.cs", "namespace B;\n\ninternal static class Second\n{\n    " + method + "\n}\n");
        Assert.Equal(5, Assert.Single(second).Line);
        var found = Repeats([.. MethodsOf("First.cs", OneRule), .. second]);
        if (repeated)
            Assert.Equal(["Positive: First.cs:6, Second.cs:5"], found);
        else
            Assert.Empty(found);
    }

    [Fact]
    public void A_method_with_a_block_is_read_to_the_end_of_the_block()
    {
        const string first = """
            public sealed class First
            {
                private readonly int _limit = 3;

                public async Task<int> CountAsync(IReadOnlyList<string> names, CancellationToken cancellationToken)
                {
                    var count = 0;
                    foreach (var name in names)
                    {
                        if (name is { Length: > 0 } && Take(name, static n => n.Length) > _limit)
                            count++;
                    }
                    await Task.Yield();
                    return count;
                }

                private static int Take(string name, Func<string, int> measure) { return measure(name); }
            }
            """;
        var second = first.Replace("First", "Second", StringComparison.Ordinal);

        var methods = MethodsOf("First.cs", first);
        Assert.Equal([("CountAsync", 5), ("Take", 17)], methods.Select(method => (method.Name, method.Line)));
        Assert.StartsWith("async Task<int> CountAsync(", methods[0].Text, StringComparison.Ordinal);
        Assert.EndsWith("return count; }", methods[0].Text, StringComparison.Ordinal);
        Assert.Equal("static int Take(string name, Func<string, int> measure) { return measure(name); }", methods[1].Text);
        Assert.Equal(
            ["CountAsync: First.cs:5, Second.cs:5", "Take: First.cs:17, Second.cs:17"],
            Repeats(methods.Concat(MethodsOf("Second.cs", second))));
        // One line of the block changed: the block is another, the method beside it is still the same.
        Assert.Equal(
            ["Take: First.cs:17, Second.cs:17"],
            Repeats(methods.Concat(MethodsOf("Second.cs", second.Replace("count++;", "count += 2;", StringComparison.Ordinal)))));
    }

    [Fact]
    public void Brackets_and_semicolons_between_quotes_end_nothing()
    {
        const string source = """"
            public static class Texts
            {
                public static string Plain() => "a } b ; c { \" d";

                public static string Verbatim() { return @"a "" } ; {"; }

                public static string Raw() => """
                    } ; { "quoted" ""
                    """;

                public static string Holes(int n, string s) => $"{{ {n:0.##} }} {(n > 0 ? "}" : ";")} {s[..1]}";

                public static string RawHoles(int n) => $$"""{ {{n}} } ; """;

                public static char Character() { return '}'; }

                public static char Quote() => '\'';

                public static bool Slashes(string s) => s == "https://example.org/a"; // } not code

                /* public static int Gone() => 1; } */
                public static int Last() => 7;
            }
            """";

        var methods = MethodsOf("Texts.cs", source);
        Assert.Equal(["Plain", "Verbatim", "Raw", "Holes", "RawHoles", "Character", "Quote", "Slashes", "Last"], methods.Select(method => method.Name));
        Assert.Equal("""static string Plain() => "a } b ; c { \" d";""", methods[0].Text);
        Assert.Equal("""static string Verbatim() { return @"a "" } ; {"; }""", methods[1].Text);
        Assert.EndsWith("""" "quoted" "" """;"""", methods[2].Text, StringComparison.Ordinal);
        Assert.EndsWith("""{s[..1]}";""", methods[3].Text, StringComparison.Ordinal);
        Assert.EndsWith(""""{ {{n}} } ; """;"""", methods[4].Text, StringComparison.Ordinal);
        Assert.Equal("static char Character() { return '}'; }", methods[5].Text);
        Assert.Equal("""static char Quote() => '\'';""", methods[6].Text);
        Assert.Equal("""static bool Slashes(string s) => s == "https://example.org/a";""", methods[7].Text);
        Assert.Equal("static int Last() => 7;", methods[8].Text);
    }

    [Fact]
    public void The_two_layers_are_as_long_as_the_text_and_keep_its_lines()
    {
        const string source = "var a = \"x;y\"; // one\r\n#if DEBUG\r\nvar b = '{'; /* two\r\nlines */ var c = $\"{a}{{\";\r\n#endif\r\n";
        var (code, shape) = Layers(source);
        Assert.Equal(source.Length, code.Length);
        Assert.Equal(source.Length, shape.Length);
        Assert.Equal(
            ["var a = \"x;y\";", "", "var b = '{';", "var c = $\"{a}{{\";", "", ""],
            code.Split("\r\n").Select(line => WhiteSpace().Replace(line, " ").Trim()));
        Assert.Equal(
            ["var a = ;", "", "var b = ' ';", "var c = ;", "", ""],
            shape.Split("\r\n").Select(line => WhiteSpace().Replace(line, " ").Trim()));
    }

    [Theory]
    // No body: nothing is written out.
    [InlineData("protected abstract Task<int> CountAsync(CancellationToken cancellationToken);", 0)]
    [InlineData("Task<int> CountAsync(CancellationToken cancellationToken);", 0)]
    [InlineData("private static partial Regex Words();", 0)]
    // No method at all.
    [InlineData("public int Limit => limit;", 0)]
    [InlineData("public int Limit { get; } = Math.Max(1, limit);", 0)]
    [InlineData("public sealed record Inner(string Name, int Limit);", 0)]
    [InlineData("private sealed class Inner(int limit) : Outer(limit);", 0)]
    [InlineData("private static readonly Lazy<int> Limit = new(() => 3);", 0)]
    [InlineData("public const string Name = \"n\";", 0)]
    [InlineData("public static event Action? Changed;", 0)]
    [InlineData("public static implicit operator int(C c) => 1;", 0)]
    [InlineData("public static C operator +(C a, C b) => a;", 0)]
    [InlineData("public C(int limit, Func<string, int> measure)\n    {\n        Limit = limit;\n    }", 0)]
    [InlineData("public string this[int index] => Names[index];", 0)]
    // Methods.
    [InlineData("public static T First<T>(IReadOnlyList<T> all) where T : class => all[0];", 1)]
    [InlineData("public static (int A, string? B) Pair(Dictionary<string, int[]> map) => (map.Count, null);", 1)]
    [InlineData("internal static Inner Make() => new Inner { Name = \"n\" };", 1)]
    [InlineData("public static string Word(int n) => n switch { 0 => \"none\", _ => \"some\" };", 1)]
    [InlineData("protected override async Task<IReadOnlyList<string>> NamesAsync()\n    {\n        static string Trim(string s) => s.Trim();\n        return [Trim(\"a\")];\n    }", 1)]
    [InlineData("public static int One() => 1;\n\n    public static int Two()\n    {\n        return 2;\n    }", 2)]
    public void Only_a_method_with_a_body_is_one(string member, int methods) =>
        Assert.Equal(methods, MethodsOf("C.cs", "public sealed class C\n{\n    " + member + "\n}\n").Count);

    [Theory]
    // The question goes on as it came.
    [InlineData("public static string? Find(string? value) => ListWords.Named(All, value);", true)]
    [InlineData("public SettingLayer SourceOf(string key) => SettingSources.Of(Sources, key);", true)]
    [InlineData("public Task<int> CountAsync(CancellationToken cancellationToken) => _inner.CountAsync(cancellationToken);", true)]
    [InlineData("public void Reset() => _inner.Reset();", true)]
    [InlineData("public async Task<int> CountAsync(CancellationToken cancellationToken) => await _inner.CountAsync(cancellationToken);", true)]
    [InlineData("protected override ValueTask<IReadOnlyList<DepositHint>> OnMessageAsync(string message, IWebSocketChannel channel, CancellationToken cancellationToken) =>\n        ValueTask.FromResult(Parse(message));", true)]
    [InlineData("public Task<IReadOnlyList<Ticker>> GetTickersAsync(HttpClient http, CancellationToken cancellationToken = default) =>\n        PublicAnswer.ReadAsync(http, Url, Parse, cancellationToken);", true)]
    [InlineData("public static int Larger(int a, string b) => Math.Max(a, Measure(b));", true)]
    // Something is decided on the way.
    [InlineData("public static string Find(string? value) => ListWords.Named(All, value) ?? Assets;", false)]
    [InlineData("public static string? Find(string? value) => ListWords.Named(All, value?.Trim());", false)]
    [InlineData("public static decimal? Positive(decimal? value) => value is > 0 ? value : null;", false)]
    [InlineData("public static string Scope(string key) => Prefix + key;", false)]
    [InlineData("public static string Plain(decimal value) => value.ToString(Format, CultureInfo.InvariantCulture);", false)]
    [InlineData("public static bool Known(string id) => Find(id) is not null;", false)]
    [InlineData("public static bool Unknown(string id) => !Known(id);", false)]
    [InlineData("public static int Next(int n) => Math.Max(n, 1);", false)]
    [InlineData("public Task<int> CountAsync() => _inner.CountAsync(true);", false)]
    [InlineData("public Task<int> CountAsync() => _inner.CountAsync(null);", false)]
    [InlineData("public Task<int> CountAsync() => _inner.CountAsync(default);", false)]
    [InlineData("public static int Count() => Rows(Limit, 100);", false)]
    [InlineData("public static int Depth(string s) => Measure(Trim(Clean(s)));", false)]
    [InlineData("public static string Name(Account a) => Clean(a.Label);", false)]
    [InlineData("public static Task<int> CountAsync(Db db) => db.Rows.CountAsync(row => row.Open);", false)]
    [InlineData("public static string? Find(string? value) => ListWords.Named(All, \"assets\");", false)]
    [InlineData("public static string? Find(string? value) { return ListWords.Named(All, value); }", false)]
    public void A_method_that_only_passes_its_question_on_holds_no_rule(string method, bool passesOn)
    {
        var read = Assert.Single(MethodsOf("C.cs", "public static class C\n{\n    " + method + "\n}"));
        Assert.Equal(passesOn, read.PassesOn);
        // Two files with it: a repeat only when it holds a rule.
        var twice = MethodsOf("C.cs", "class C\n{\n    " + method + "\n}").Concat(MethodsOf("D.cs", "class D\n{\n    " + method + "\n}"));
        Assert.Equal(passesOn ? 0 : 1, Repeats(twice).Count());
    }
}
