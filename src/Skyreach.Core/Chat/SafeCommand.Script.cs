using System.Text;
using System.Text.RegularExpressions;

namespace Skyreach.Core.Chat;

internal sealed partial record SafeCommand
{
    /// <summary>The script has something in it that this reader does not know for sure.</summary>
    private sealed class NotRead(CommandConcern concern = CommandConcern.Unclear) : Exception
    {
        public CommandConcern Concern => concern;
    }

    private enum What { Text, Number, Path, File, Null }

    /// <summary>One thing that an expression can be: texts, or the objects of Resolve-Path and Get-Item for these paths.</summary>
    private sealed record Option(What What, params string[] Items)
    {
        /// <summary>Written as a list, also when it has only one entry. Adding to it does not join texts.</summary>
        public bool IsList { get; init; }
        public string Key => $"{What}{IsList}\n" + string.Join('\n', Items);
    }

    /// <summary>Everything that an expression can be. Without options it can be anything, and nothing may be deleted by it.</summary>
    private sealed record Value(IReadOnlyList<Option>? Options)
    {
        private const int Most = 64, Longest = 32_000;
        public static readonly Value Unknown = new((IReadOnlyList<Option>?)null);
        public static readonly Value Null = Of(new Option(What.Null));
        public static Value Of(params Option[] options) => new(options);
        public static Value Text(string text) => Of(new Option(What.Text, text));

        public static Value Any(IEnumerable<Value> values)
        {
            var all = values.ToList();
            if (all.Any(v => v.Options == null)) return Unknown;
            var options = all.SelectMany(v => v.Options!).DistinctBy(o => o.Key).ToList();
            return options.Count is 0 or > Most || options.Sum(o => o.Items.Sum(i => i.Length + 1)) > Longest ? Unknown : new(options);
        }

        public Value Each(Func<Option, Option?> change)
        {
            if (Options == null) return Unknown;
            var all = Options.Select(change).ToList();
            return all.Any(o => o == null) ? Unknown : Any([new(all!)]);
        }

        /// <summary>As the text of an argument. Null when it cannot be told. What is $null gives an error and no text.</summary>
        public IReadOnlyList<string[]>? Texts => Options == null || Options.Any(o => o.What == What.File) ? null : Options.Select(o => o.Items).ToList();
        public string? Single => Options is [{ What: What.Text or What.Number or What.Path, Items: [var only] }] ? only : null;
    }

    private delegate Value Node(Scope scope);
    private sealed record Argument(Node Value, bool Dash = false, bool Quoted = false, Node? Block = null);

    private sealed class Scope(Effects effects)
    {
        public Effects Effects => effects;
        public Dictionary<string, Value> Variables { get; private init; } = new(StringComparer.OrdinalIgnoreCase);
        public Scope Copy() => new(effects) { Variables = new(Variables, StringComparer.OrdinalIgnoreCase) };

        /// <summary>A statement that fails or does not run leaves the old value, so a new one only adds to what the variable can be.</summary>
        public void Assign(string name, Value value) => Variables[name] = Variables.TryGetValue(name, out var old) ? Value.Any([old, value]) : value;

        /// <summary>Whether every variable can be just what it can be there.</summary>
        public bool Same(Scope other) => Variables.Count == other.Variables.Count && Variables.All(v => other.Variables.TryGetValue(v.Key, out var value)
            && (v.Value.Options == null ? value.Options == null : value.Options != null && v.Value.Options.Select(o => o.Key).ToHashSet().SetEquals(value.Options.Select(o => o.Key))));

        public void Join(params Scope[] ways)
        {
            foreach (var name in ways.SelectMany(w => w.Variables.Keys).ToHashSet(StringComparer.OrdinalIgnoreCase))
                Variables[name] = Value.Any(ways.Select(w => w.Variables.GetValueOrDefault(name) ?? Value.Unknown));
        }
    }

    /// <summary>
    /// Reads the structure of a PowerShell script, without running any of it. Every branch counts, and no condition is trusted: a check can only keep the script
    /// from doing something. What is not listed here ends the reading.
    /// </summary>
    /// <param name="lenient">Only looks for what a command says that it creates. The file system has to confirm that, so the rest may stay unread.</param>
    private sealed partial class ScriptReader(string script, bool lenient)
    {
        private int _at, _depth;

        // Deeper than anything that somebody writes by hand, and far from the end of the stack.
        private T Deeper<T>(Func<T> read)
        {
            if (++_depth > 40) throw new NotRead();
            var result = read();
            _depth--;
            return result;
        }

        private char Here => At(0);
        private char At(int offset) => _at + offset < script.Length ? script[_at + offset] : '\0';
        private bool Ended => _at >= script.Length;

        // PowerShell takes typographic quotes and dashes for plain ones, and some signs show nothing.
        private static bool IsReadable(char c) => c is '\r' or '\n' or '\t' || IsPlain(c) ||
            c > 127 && char.GetUnicodeCategory(c) is System.Globalization.UnicodeCategory.OtherPunctuation or System.Globalization.UnicodeCategory.OtherSymbol;

        public void Run(Scope scope)
        {
            if (script.Any(c => lenient ? c is >= '\uE000' and <= '\uF8FF' : !IsReadable(c))) throw new NotRead();
            if (!lenient)
            {
                // All of it has to be readable before any of it counts.
                var all = Statements('\0');
                foreach (var statement in all) statement(scope);
                return;
            }
            while (true)
            {
                SkipLines();
                if (Ended) return;
                var start = _at;
                try { Statement()(scope); AtEnd(); }
                catch (NotRead)
                {
                    (_at, _depth) = (start, 0);
                    SkipUnread();
                    foreach (Match set in AnyAssignment().Matches(script[start.._at])) scope.Variables[set.Groups[1].Value] = Value.Unknown;
                }
            }
        }

        private List<Node> Statements(char end)
        {
            var all = new List<Node>();
            while (true)
            {
                SkipLines();
                if (Ended ? end == '\0' : Here == end)
                {
                    if (!Ended) _at++;
                    return all;
                }
                if (Ended) throw new NotRead();
                all.Add(Statement());
                AtEnd();
            }
        }

        private void AtEnd()
        {
            SkipSpace();
            if (!Ended && !(Here is ';' or '\r' or '\n' or ')' or '}' || Here == '&' && At(1) == '&' || Here == '|' && At(1) == '|')) throw new NotRead();
        }

        private Node Statement() => Deeper(ReadStatement);
        private Node ReadStatement()
        {
            if (Match(Assignment()) is { } set)
            {
                var name = set.Groups[1].Value;
                if (!lenient && Reserved().IsMatch(name)) throw new NotRead();
                SkipLines();
                var value = Statement();
                if (set.Groups[2].Value != "=") return scope => { value(scope); scope.Variables[name] = Value.Unknown; return Value.Unknown; };
                return scope => { scope.Assign(name, value(scope)); return Value.Unknown; };
            }
            if (lenient && Match(Environment()) is { } environment)
            {
                var value = Statement();
                if (environment.Groups[1].Value.ToLowerInvariant() is "temp" or "tmp") return scope => { scope.Effects.Temp = null; return Value.Unknown; };
                return scope => { value(scope); return Value.Unknown; };
            }
            switch (Match(Keyword())?.Groups[1].Value.ToLowerInvariant())
            {
                case "if": return If();
                case "foreach": return Loop();
                case "throw":
                    SkipSpace();
                    var said = Ended || Here is ';' or '\r' or '\n' or '}' ? null : Pipeline();
                    return scope => { said?.Invoke(scope); return Value.Unknown; };
                case not null: throw new NotRead();
            }
            return Pipeline();
        }

        private Node If()
        {
            var ways = new List<(Node Condition, List<Node> Body)>();
            List<Node>? otherwise = null;
            while (true)
            {
                ways.Add((Parentheses(), Block()));
                var back = _at;
                SkipLines();
                var next = Match(Else())?.Groups[1].Value.ToLowerInvariant();
                if (next == "elseif") continue;
                if (next == "else") otherwise = Block();
                else _at = back;
                break;
            }
            return scope =>
            {
                var ends = new List<Scope>();
                foreach (var (condition, body) in ways)
                {
                    condition(scope);
                    var way = scope.Copy();
                    foreach (var statement in body) statement(way);
                    ends.Add(way);
                }
                var last = scope.Copy();
                foreach (var statement in otherwise ?? []) statement(last);
                scope.Join([.. ends, last]);
                return Value.Unknown;
            };
        }

        private Node Loop()
        {
            SkipSpace();
            if (Match(LoopHead()) is not { } head || Reserved().IsMatch(head.Groups[1].Value)) throw new NotRead();
            var items = Pipeline();
            SkipLines();
            Take(')');
            var body = Block();
            var name = head.Groups[1].Value;
            return scope =>
            {
                var all = items(scope);
                void Round(Value item)
                {
                    if (++scope.Effects.Rounds > 200) throw new NotRead();
                    scope.Variables[name] = item;
                    foreach (var statement in body) statement(scope);
                }
                if (all.Options is [{ What: What.Text or What.Path or What.File } only])
                {
                    foreach (var item in only.Items) Round(Value.Of(new Option(only.What, item)));
                    return Value.Unknown;
                }
                // Any number of rounds, until another one adds nothing to what the variables can be.
                scope.Variables[name] = Value.Unknown;
                while (true)
                {
                    var before = scope.Copy();
                    Round(Value.Unknown);
                    scope.Join(before, scope.Copy());
                    if (scope.Same(before)) return Value.Unknown;
                }
            };
        }

        private List<Node> Block()
        {
            SkipLines();
            Take('{');
            return Statements('}');
        }

        private Node Parentheses()
        {
            SkipSpace();
            Take('(');
            SkipLines();
            var inside = Pipeline();
            SkipLines();
            Take(')');
            return inside;
        }

        private Node Pipeline()
        {
            SkipSpace();
            var first = StartsExpression() ? Expression(commas: true) : Command(piped: false);
            var rest = new List<Node>();
            while (true)
            {
                SkipSpace();
                if (Match(ErrorStream()) != null) continue;
                if (Here != '|' || At(1) == '|') break;
                _at++;
                SkipLines();
                rest.Add(Command(piped: true));
            }
            return rest.Count == 0 ? first : scope =>
            {
                first(scope);
                foreach (var part in rest) part(scope);
                return Value.Unknown;
            };
        }

        private bool StartsExpression() => Here is '$' or '\'' or '"' or '(' or '[' or '!' or '@' || char.IsAsciiDigit(Here) || Here == '-';

        // Expressions. Only joined texts and lists keep a value, so the order of other operators does not matter.

        private Node Expression(bool commas)
        {
            var parts = new List<Node> { Unary() };
            var signs = new HashSet<string>();
            while (true)
            {
                SkipSpace();
                if (Here == ',' && commas) { _at++; signs.Add(","); }
                else if (Here == '+' && At(1) is not ('+' or '=')) { _at++; signs.Add("+"); }
                else if (Match(Operator()) != null) signs.Add("-");
                else break;
                SkipLines();
                parts.Add(Unary());
            }
            if (parts.Count == 1) return parts[0];
            var sign = signs.Count == 1 ? signs.Single() : "-";
            return scope =>
            {
                var values = parts.Select(p => p(scope)).ToList();
                return sign == "-" ? Value.Unknown : values.Aggregate((a, b) => Combine(a, b, (x, y) =>
                    x.What is not (What.Text or What.Path or What.File) || y.What != x.What ? null
                    : sign == "," || x.IsList || x.Items.Length != 1 ? new(x.What, [.. x.Items, .. y.Items]) { IsList = true }
                    : x.What == What.Text && !y.IsList && y.Items.Length == 1 ? new(What.Text, x.Items[0] + y.Items[0]) : null));
            };
        }

        private static Value Combine(Value left, Value right, Func<Option, Option, Option?> join)
        {
            if (left.Options == null || right.Options == null) return Value.Unknown;
            var all = left.Options.SelectMany(l => right.Options.Select(r => join(l, r))).ToList();
            return all.Any(o => o == null) ? Value.Unknown : Value.Any([new(all!)]);
        }

        private Node Unary() => Deeper(ReadUnary);
        private Node ReadUnary()
        {
            SkipSpace();
            if (Here == '!' || Match(Negation()) != null)
            {
                if (Here == '!') _at++;
                var inside = Unary();
                return scope => { inside(scope); return Value.Unknown; };
            }
            return Members(Primary());
        }

        private Node Primary()
        {
            if (Here == '(') return Parentheses();
            if (Here == '\'' || Here == '"') return Quoted();
            if (Match(HereString()) is { } here) return lenient && here.Success ? _ => Value.Unknown : throw new NotRead();
            if (Here is '$' or '@' && At(1) == '(')
            {
                var list = Here == '@';
                _at += 2;
                var inside = Statements(')');
                return scope =>
                {
                    var values = inside.Select(s => s(scope)).ToList();
                    return values.Count switch
                    {
                        0 when list => Value.Of(new Option(What.Text) { IsList = true }),
                        1 when list => values[0].Each(o => o.What is What.Number or What.Null ? null : o with { IsList = true }),
                        1 => values[0], _ => Value.Unknown
                    };
                };
            }
            if (Here == '$') return Variable();
            if (Match(Digits()) is { } number) return _ => Value.Of(new Option(What.Number, number.Value));
            if (Match(Static()) is { } call)
            {
                var type = call.Groups[1].Value.ToLowerInvariant();
                if (type.StartsWith("system.", StringComparison.Ordinal)) type = type[7..];
                var member = type + "::" + call.Groups[2].Value.ToLowerInvariant();
                if (Here != '(') return member == "io.fileattributes::reparsepoint" ? _ => Value.Unknown : throw new NotRead();
                var arguments = Arguments();
                return scope => scope.Effects.Static(member, [.. arguments.Select(a => a(scope))]);
            }
            throw new NotRead();
        }

        private Node Variable()
        {
            if (Match(VariableName()) is not { } found) throw new NotRead();
            var name = found.Groups[2].Value;
            if (found.Groups[1].Success) return scope => scope.Effects.FromEnvironment(name);
            // A variable that nobody set could come from somewhere else.
            return scope => name.ToLowerInvariant() == "null" ? Value.Null : scope.Variables.GetValueOrDefault(name) ?? Value.Unknown;
        }

        private List<Node> Arguments()
        {
            Take('(');
            var all = new List<Node>();
            SkipLines();
            if (Here != ')')
                while (true)
                {
                    SkipLines();
                    all.Add(Expression(commas: false));
                    SkipLines();
                    if (Here != ',') break;
                    _at++;
                }
            Take(')');
            return all;
        }

        private Node Members(Node value)
        {
            for (var count = 0; Match(Member()) is { } member; count++)
            {
                if (count > 20) throw new NotRead();
                var (target, name) = (value, member.Groups[1].Value.ToLowerInvariant());
                if (Here == '(')
                {
                    var arguments = Arguments();
                    value = scope => scope.Effects.Method(target(scope), name, [.. arguments.Select(a => a(scope))]);
                }
                else value = scope => Effects.Property(target(scope), name);
            }
            return Here is '[' or '.' or ':' ? throw new NotRead() : value;
        }

        private Node Quoted()
        {
            var quote = Here;
            _at++;
            if (quote == '\'')
            {
                var text = new StringBuilder();
                for (; ; _at++)
                {
                    if (Ended) throw new NotRead();
                    if (Here == '\'' && At(1) != '\'') break;
                    if (Here == '\'') _at++;
                    text.Append(Here);
                }
                _at++;
                return _ => Value.Text(text.ToString());
            }
            var parts = new List<Node>();
            while (Here != '"') parts.Add(Part('"'));
            _at++;
            return Written(parts);
        }

        /// <summary>The next piece of a text in which variables count.</summary>
        private Node Part(char end)
        {
            if (Ended || Here == '`') throw new NotRead();
            if (Here == '$')
            {
                if (At(1) == '(') return Primary();
                if (char.IsAsciiLetter(At(1)) || At(1) == '_')
                {
                    var variable = Variable();
                    return Here is '[' or ':' ? throw new NotRead() : variable;
                }
                if (At(1) is '{' or '$' or '^' or '?' or ':') throw new NotRead();
            }
            var start = _at++;
            while (!Ended && Here != end && Here is not ('$' or '`' or '"') && (end == '"' || IsWord(Here))) _at++;
            var text = script[start.._at];
            return _ => Value.Text(text);
        }

        private static Node Written(List<Node> parts) => scope => parts.Select(p => p(scope)).Aggregate(Value.Text(""), (a, b) => Combine(a, b, (x, y) =>
            y.What == What.Null ? x : y.What is What.Text or What.Number or What.Path && y.Items.Length == 1 ? new(What.Text, x.Items[0] + y.Items[0]) : null));

        // Commands

        private static bool IsWord(char c) => IsLetter(c) || "_-./\\:=~^%*?+".Contains(c);
        private bool AtDelimiter => Ended || Here is ' ' or '\t' or '\r' or '\n' or ';' or '|' or ')' or '}' or ',' || Here == '&' && At(1) == '&';

        private Node Command(bool piped)
        {
            if (Match(CommandName()) is not { } name || !AtDelimiter) throw new NotRead();
            var arguments = new List<Argument>();
            while (true)
            {
                SkipSpace();
                if (Match(ErrorStream()) != null) continue;
                if (Ended || Here is ';' or '|' or '\r' or '\n' or ')' or '}' || Here == '&' && At(1) == '&') break;
                arguments.Add(One());
            }
            return scope => scope.Effects.Command(name.Value.ToLowerInvariant(), arguments, piped, scope);
        }

        private Argument One()
        {
            if (Here == '{')
            {
                var block = Block();
                return new(_ => Value.Unknown, Block: scope =>
                {
                    var inside = scope.Copy();
                    inside.Variables["_"] = Value.Unknown;
                    var before = inside.Copy();
                    foreach (var statement in block) statement(inside);
                    // It can run many times, and what it sets stays after it.
                    return lenient || inside.Same(before) ? Value.Unknown : throw new NotRead();
                });
            }
            var dash = Here == '-';
            var quoted = Here is '\'' or '"';
            var values = new List<Node> { Item() };
            while (Here == ',')
            {
                _at++;
                SkipLines();
                values.Add(Item());
            }
            if (!AtDelimiter || dash && values.Count > 1) throw new NotRead();
            return new(values.Count == 1 ? values[0] : scope => values.Select(v => v(scope)).Aggregate((a, b) => Combine(a, b, (x, y) =>
                x.What is What.Text or What.Path && y.What is What.Text or What.Path ? new(What.Text, [.. x.Items, .. y.Items]) : null)), dash, quoted);
        }

        private Node Item()
        {
            if (Here is '\'' or '"') return Quoted();
            if (Here is '(' or '@' || Here == '$' && At(1) == '(') return Members(Primary());
            var start = _at;
            if (Here == '$')
            {
                var variable = Variable();
                if (Here is not ('\\' or '/')) return Members(variable);
                _at = start;
            }
            var parts = new List<Node>();
            while (!AtDelimiter)
            {
                if (Here is '\'' or '"') parts.Add(_at == start ? throw new NotRead() : Quoted());
                else if (Here == '$' || IsWord(Here)) parts.Add(Part(' '));
                else throw new NotRead();
            }
            return parts.Count == 0 ? throw new NotRead() : Written(parts);
        }

        // Places in the text

        private Match? Match(Regex what)
        {
            var found = what.Match(script, _at);
            if (!found.Success || found.Index != _at) return null;
            _at += found.Length;
            return found;
        }

        private void Take(char c)
        {
            if (Here != c) throw new NotRead();
            _at++;
        }

        private void SkipSpace()
        {
            while (Here is ' ' or '\t') _at++;
            if (Here == '#') while (!Ended && Here is not ('\r' or '\n')) _at++;
        }

        private void SkipLines()
        {
            for (var start = -1; start != _at;)
            {
                start = _at;
                SkipSpace();
                while (Here is '\r' or '\n' or ';') _at++;
                if (Here == '&' && At(1) == '&' || Here == '|' && At(1) == '|') _at += 2;
            }
        }

        /// <summary>Goes to the end of a statement that was not read.</summary>
        private void SkipUnread()
        {
            for (var depth = 0; !Ended; _at++)
            {
                if (Match(HereString()) is not null) { _at--; continue; }
                switch (Here)
                {
                    case '`': _at++; break;
                    case '\'' or '"':
                        var quote = Here;
                        for (_at++; !Ended && Here != quote; _at++) if (quote == '"' && Here == '`') _at++;
                        break;
                    case '(' or '{' or '[': depth++; break;
                    case ')' or '}' or ']': depth--; break;
                    case ';' or '\n' when depth <= 0: return;
                }
            }
        }

        [GeneratedRegex(@"\$([A-Za-z_]\w*)[ \t]*\+?=(?!=)", RegexOptions.CultureInvariant)] private static partial Regex AnyAssignment();
        [GeneratedRegex(@"\G(?:\$([A-Za-z_]\w*)[ \t]*(\+?=)(?!=))", RegexOptions.CultureInvariant)] private static partial Regex Assignment();
        [GeneratedRegex(@"\G(?:\$env:([A-Za-z_]\w*)[ \t]*=[ \t]*)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)] private static partial Regex Environment();
        // Variables that change how PowerShell itself works, or that it fills.
        [GeneratedRegex(@"\A(ps.*|ofs|_|args|input|home|pwd|error|host|this|matches|profile|executioncontext|lastexitcode|true|false|null|foreach|switch|sender|event|eventargs|eventsubscriber|maximum.*|myinvocation|outputencoding|stacktrace|shellid)\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
        private static partial Regex Reserved();
        [GeneratedRegex(@"\G(?:(if|foreach|throw|for|while|do|switch|try|catch|finally|trap|function|filter|param|begin|process|end|class|enum|using|return|exit|break|continue|else|elseif|data|dynamicparam|workflow|configuration|parallel|sequence|inlinescript|hidden|static)(?![\w.-]))", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
        private static partial Regex Keyword();
        [GeneratedRegex(@"\G(?:(elseif|else)(?![\w.-]))", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)] private static partial Regex Else();
        [GeneratedRegex(@"\G(?:\([ \t]*\$([A-Za-z_]\w*)[ \t]+in[ \t]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)] private static partial Regex LoopHead();
        [GeneratedRegex(@"\G(?:2>(\$null(?!\w)|&1(?!\w)))", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)] private static partial Regex ErrorStream();
        [GeneratedRegex(@"\G(?:-([ci]?(eq|ne|gt|ge|lt|le|like|notlike|match|notmatch|contains|notcontains|in|notin|replace|split)|and|or|xor|band|bor|join|is|isnot)(?![\w-]))", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
        private static partial Regex Operator();
        [GeneratedRegex(@"\G(?:-(not|bnot)(?![\w-]))", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)] private static partial Regex Negation();
        [GeneratedRegex(@"\G(?:@(['""])[ \t]*\r?\n[\s\S]*?\n\1@)", RegexOptions.CultureInvariant)] private static partial Regex HereString();
        [GeneratedRegex(@"\G(?:[0-9]{1,9}(?![\w.]))", RegexOptions.CultureInvariant)] private static partial Regex Digits();
        [GeneratedRegex(@"\G(?:\[([A-Za-z]+(?:\.[A-Za-z]+)*)\]::([A-Za-z]+)(?!\w))", RegexOptions.CultureInvariant)] private static partial Regex Static();
        [GeneratedRegex(@"\G(?:\$(env:)?([A-Za-z_]\w*)(?![\w?]))", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)] private static partial Regex VariableName();
        [GeneratedRegex(@"\G(?:\.([A-Za-z]+)(?!\w))", RegexOptions.CultureInvariant)] private static partial Regex Member();
        [GeneratedRegex(@"\G(?:[A-Za-z][A-Za-z0-9]*(-[A-Za-z0-9]+)*(\.exe)?(?![\w.\\/:-]))", RegexOptions.CultureInvariant)] private static partial Regex CommandName();
    }
}
