using System.Text;
using System.Text.RegularExpressions;

namespace Skyreach.Core.Chat;

internal sealed partial record SafeCommand
{
    /// <summary>A command that deletes only what this turn of the task made. See <see cref="TemporaryBuilds"/>.</summary>
    public TemporaryBuilds.Snapshot? Build { get; init; }
    /// <summary>Why a command that deletes was not one of those. Without paths, so it can be logged.</summary>
    public string CleanupGap { get; init; } = "";

    private const int LongestCleanup = 8000;

    /// <summary>What the shell of an approval request runs. Null for another shell, other options or a profile, which could give names another meaning.</summary>
    internal static string? ShellScript(string command, bool profiles = false)
    {
        if (Arguments(command) is not [var shell, .. var rest] || !Shells.Contains(shell, StringComparer.OrdinalIgnoreCase) || !File.Exists(shell)) return null;
        if (rest is ["-NoProfile", .. var after]) rest = after;
        else if (!profiles && HasProfile()) return null;
        return rest is ["-Command", var script] ? script : null;
    }

    private static bool HasProfile()
    {
        var documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        return documents.Length == 0 || new[] { "PowerShell", "WindowsPowerShell" }.Any(shell =>
            new[] { "profile.ps1", "Microsoft.PowerShell_profile.ps1" }.Any(file => File.Exists(Path.Combine(documents, shell, file))));
    }

    /// <summary>Checks a script that deletes. It passes only when each thing it can delete is proven to be made in this turn, and all else in it only looks.</summary>
    private static SafeCommand Cleanup(string script, string folder, string cwd, TemporaryBuilds builds)
    {
        SafeCommand No(CommandConcern concern, string gap) => new(concern, [], script) { CleanupGap = gap };
        if (script.Length > LongestCleanup) return No(CommandConcern.Unclear, "script too long");
        var effects = new Effects(folder, cwd) { Near = builds.IsNear, Owns = builds.Owns };
        try { new ScriptReader(script, lenient: false).Run(new Scope(effects)); }
        catch (NotRead error) { return No(error.Concern, error.Concern == CommandConcern.Outside ? "looks outside the task" : "script has more than cleanup and checks"); }
        if (effects.Removed.Count == 0) return No(CommandConcern.Deleting, "no fixed target");
        if (!effects.Removed.All(builds.Owns)) return No(CommandConcern.Deleting, "no proof of creation in this turn");
        return builds.Check(effects.Removed, folder) is { } snapshot
            ? new SafeCommand(CommandConcern.None, ["remove-item", .. effects.Operations.Distinct()], script) { Build = snapshot }
            : No(CommandConcern.Deleting, "contents not safe or not stable");
    }

    /// <summary>A folder or file that a command says it creates. <paramref name="Name"/> is a pattern when the command makes up a part of the name.</summary>
    internal sealed record Creation(string Parent, string Name, bool IsFile)
    {
        public bool IsRandom => Name.Any(c => c is >= Hex and <= Sign);
        public string Path => System.IO.Path.Combine(Parent, Name);
        public Regex Pattern => new(@"(?<![\w.-])" + Regex.Escape(Parent + "\\").Replace(@"\\", @"[\\/]") + "(" + NamePattern + @")(?![\w-])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        public bool Fits(string name) => Regex.IsMatch(name, $@"\A(?:{NamePattern})\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private string NamePattern => string.Concat(Name.Select(c => c switch { Hex => "[0-9a-f]", Letter => "[a-z0-9]", Sign => @"[^\\/:*?""<>|\s]", _ => Regex.Escape(c.ToString()) }));
    }

    // Stand for one character that the command makes up.
    private const char Hex = '\uE001', Letter = '\uE002', Sign = '\uE003';

    /// <summary>What a command says that it creates. This alone proves nothing.</summary>
    internal static IReadOnlyList<Creation> Creations(string command, string cwd)
    {
        if (command.Length > 20_000 || ShellScript(command, profiles: true) is not { } script) return [];
        var effects = new Effects(cwd, cwd) { Creates = [] };
        var scope = new Scope(effects);
        scope.Variables["pwd"] = Value.Of(new Option(What.Path, cwd));
        new ScriptReader(script, lenient: true).Run(scope);
        return effects.Creates.DistinctBy(c => (c.Path.ToUpperInvariant(), c.IsFile)).Take(32).ToList();
    }

    /// <summary>What the parts of a script do. Nothing here runs, it only follows the values.</summary>
    private sealed class Effects(string folder, string cwd)
    {
        public Func<string, bool> Near { get; init; } = _ => false;
        public Func<string, bool> Owns { get; init; } = _ => false;
        public List<string> Removed { get; } = [];
        public List<string> Operations { get; } = [];
        /// <summary>Not null while reading a command that creates something. Then nothing is refused, because nothing is approved.</summary>
        public List<Creation>? Creates { get; init; }
        public string? Temp { get; set; } = TempFolder();
        public int Rounds;
        private bool _moved;

        private static string? TempFolder()
        {
            var temp = Path.TrimEndingDirectorySeparator(Path.GetTempPath());
            return new[] { "TEMP", "TMP" }.All(name => temp.Equals(Path.TrimEndingDirectorySeparator(Environment.GetEnvironmentVariable(name) ?? ""), StringComparison.OrdinalIgnoreCase)) ? temp : null;
        }

        public Value FromEnvironment(string name) => name.ToLowerInvariant() is "temp" or "tmp" && Temp != null ? Value.Text(Temp) : Value.Unknown;

        public Value Static(string member, Value[] arguments)
        {
            switch (member, arguments)
            {
                case ("io.path::gettemppath", []): return Temp == null ? Value.Unknown : Value.Text(Temp + "\\");
                case ("io.path::getfullpath", [var path]): return path.Each(o => o is { What: What.Text or What.Path, Items: [var text] } && Path.IsPathFullyQualified(text) ? new(What.Text, Path.GetFullPath(text)) : null);
                case ("io.path::combine", [var left, var right]): return Joined(left, right);
                case ("io.path::getfilename" or "io.path::getdirectoryname", [var path]): return path.Each(o => o is { What: What.Text or What.Path, Items: [var text] }
                    && (member.EndsWith("filename", StringComparison.Ordinal) ? Path.GetFileName(text) : Path.GetDirectoryName(text)) is { Length: > 0 } part ? new(What.Text, part) : null);
                case ("io.file::exists" or "io.directory::exists", [var path]): Look(path); return Value.Unknown;
                case ("string::isnullorempty" or "string::isnullorwhitespace", [_]): return Value.Unknown;
            }
            if (Creates == null) throw new NotRead();
            switch (member, arguments)
            {
                case ("guid::newguid", []): return Value.Text(string.Join('-', new[] { 8, 4, 4, 4, 12 }.Select(n => new string(Hex, n))));
                case ("io.path::getrandomfilename", []): return Value.Text(RandomName);
                case ("io.directory::createtempsubdirectory", []): return Create(Temp == null ? Value.Unknown : Value.Text(Temp + "\\" + RandomName), false);
                case ("io.directory::createtempsubdirectory", [var prefix]): return Create(Temp == null ? Value.Unknown : prefix.Each(o => o is { What: What.Text, Items: [var text] } ? new(What.Text, Temp + "\\" + text + RandomName) : null), false);
                case ("io.directory::createdirectory", [var path]): return Create(path, false);
                case ("io.compression.zipfile::extracttodirectory", [_, var path]): return Create(path, false);
                case ("io.file::writealltext" or "io.file::writeallbytes" or "io.file::writealllines", [var path, ..]): return Create(path, true);
            }
            return Value.Unknown;
        }

        private static readonly string RandomName = new string(Letter, 8) + "." + new string(Letter, 3);

        /// <summary>Only what reads. On a file, some others with harmless names write.</summary>
        public Value Method(Value target, string name, Value[] arguments)
        {
            if (Creates != null && name is "tostring" && target.Single is { } text)
                return arguments is [var format] && format.Single?.Equals("N", StringComparison.OrdinalIgnoreCase) == true && text.Length == 36 && text.All(c => c is Hex or '-') ? Value.Text(text.Replace("-", "")) : target;
            if (Creates != null && name is "substring" && arguments is [var from, var count] && int.TryParse(from.Single, out var start) && int.TryParse(count.Single, out var length) && start >= 0 && length is > 0 and < 100)
                return target.Options == null ? Value.Text(new string(Sign, length)) : target.Each(o => o is { What: What.Text, Items: [var all] } && start + length <= all.Length ? new(What.Text, all.Substring(start, length)) : null);
            if (name == "trimend" && arguments is [var signs] && signs.Single is { Length: > 0 } ends)
                return target.Each(o => o is { What: What.Text, Items: [var all] } ? new(What.Text, all.TrimEnd(ends.ToCharArray())) : o.What == What.Null ? o : null);
            return name is "trimend" or "trimstart" or "trim" or "startswith" or "endswith" or "contains" or "hasflag" or "tostring" or "tolower" or "toupper" or "tolowerinvariant" or "toupperinvariant" or "substring" or "equals"
                || Creates != null ? Value.Unknown : throw new NotRead();
        }

        public static Value Property(Value target, string name) => name switch
        {
            "fullname" => target.Each(o => o.What switch { What.File => new(What.Text, o.Items), What.Null => o, _ => null }),
            "path" or "providerpath" => target.Each(o => o.What switch { What.Path => new(What.Text, o.Items), What.Null => o, _ => null }),
            "parent" => target.Each(o => o.What switch { What.File when o.Items.All(i => Path.GetDirectoryName(i) != null) => new(What.File, [.. o.Items.Select(i => Path.GetDirectoryName(i)!)]), What.Null => o, _ => null }),
            _ => Value.Unknown
        };

        public Value Command(string name, IReadOnlyList<Argument> written, bool piped, Scope scope)
        {
            if (name.EndsWith(".exe", StringComparison.Ordinal)) name = name[..^4];
            var arguments = written.Select(a => (a.Value, a.Dash, a.Quoted, a.Block, Is: a.Block != null ? Value.Unknown : a.Value(scope))).ToList();
            foreach (var argument in arguments) argument.Block?.Invoke(scope);
            var (options, plain) = (new Dictionary<string, Value>(), new List<Value>());
            // Git has options of its own, and they stay as they are.
            if (name == "git") return Git([.. arguments.Select(a => (a.Is, a.Quoted))], piped);
            var switches = Switches(name);
            for (var i = 0; i < arguments.Count; i++)
            {
                if (!arguments[i].Dash) { plain.Add(arguments[i].Is); continue; }
                if (arguments[i].Is.Single is not { } option) throw new NotRead();
                option = option[1..].ToLowerInvariant();
                if (option is "ea") option = "erroraction";
                if (!switches.On.Contains(option) && !switches.With.Contains(option) && option != "erroraction" && Creates == null) throw new NotRead(CommandConcern.Unknown);
                var takes = option == "erroraction" || switches.With.Contains(option);
                if (takes && (i + 1 == arguments.Count || arguments[i + 1].Dash) || !options.TryAdd(option, takes ? arguments[++i].Is : Value.Null)) throw new NotRead();
            }
            if (options.Remove("erroraction", out var action) && !(action.Single?.ToLowerInvariant() is "stop" or "continue" or "silentlycontinue" or "ignore")) throw new NotRead();
            Value? Option(params string[] names) => names.Select(n => options.GetValueOrDefault(n)).FirstOrDefault(v => v != null);
            Value? Path(int at = 0) => Option("literalpath") ?? Option("path") ?? (at < plain.Count ? plain[at] : null);

            if (Creates != null) CreatedBy(name, options, plain, Option, Path);
            switch (name)
            {
                case "join-path" when !piped:
                    return (Option("path") ?? plain.FirstOrDefault(), Option("childpath") ?? plain.ElementAtOrDefault(options.ContainsKey("path") ? 0 : 1)) is ({ } left, { } right) && options.Count + plain.Count == 2
                        ? Joined(left, right) : throw new NotRead();
                case "split-path" when !piped && Path() is { } path && plain.Count <= 1:
                    return path.Each(o => o.What switch
                    {
                        What.Text or What.Path when o.Items is [var one] && (options.ContainsKey("leaf") ? System.IO.Path.GetFileName(one) : System.IO.Path.GetDirectoryName(one)) is { Length: > 0 } part => new(What.Text, part),
                        What.Null => o, _ => null
                    });
                case "resolve-path" when !piped && Path() is { } path && plain.Count <= 1: return Found(path, What.Path);
                case "get-item" when !piped && Path() is { } path && plain.Count <= 1: return Found(path, What.File);
                case "test-path" when !piped && Path() is { } path && plain.Count <= 1: Look(path); return Value.Unknown;
                case "get-childitem" when !piped && plain.Count <= 1: Look(Path() ?? Value.Text(cwd), lists: true); return Value.Unknown;
                case "get-location" when !piped && arguments.Count == 0: return Value.Of(new Option(What.Path, cwd));
                case "remove-item" when !piped && Creates == null && Path() is { } path && plain.Count <= 1: Remove(path); return Value.Unknown;
                case "write-output" or "write-host" or "get-date" when !piped: return Value.Unknown;
                case "get-process" when !piped: return Value.Unknown;
                case "get-ciminstance" when !piped && plain is [{ Single: "Win32_Process" }]: return Value.Unknown;
                case "where-object" or "foreach-object" or "select-object" or "sort-object" or "measure-object" or "group-object" or "format-list" or "format-table" or "out-null" or "out-string" when piped: return Value.Unknown;
                case "select-string" when piped && Path(1) is null: return Value.Unknown;
            }
            if (Creates != null) return Value.Unknown;
            Reads(name, [.. arguments.Select(a => (a.Is, a.Dash))], piped);
            return Value.Unknown;
        }

        private static (string[] On, string[] With) Switches(string name)
        {
            static (string[], string[]) Of(string on, string with) => (on.Split(' '), with.Split(' '));
            return name switch
            {
                "join-path" => Of("", "path childpath"),
                "split-path" => Of("parent leaf", "path literalpath"),
                "resolve-path" => Of("", "path literalpath"),
                "get-item" => Of("force", "path literalpath"),
                "test-path" => Of("", "path literalpath pathtype"),
                "get-childitem" => Of("force recurse file directory name hidden", "path literalpath filter attributes depth"),
                "remove-item" => Of("force recurse", "path literalpath"),
                "write-output" or "write-host" => Of("", ""),
                "get-date" => Of("asutc", "format"),
                "get-process" => Of("", "name id"),
                "get-ciminstance" => Of("", "filter classname"),
                "where-object" => Of("", "property value eq ne in notin like notlike match notmatch contains notcontains gt ge lt le ceq cne clike cnotlike cmatch cnotmatch cin cnotin"),
                "select-object" => Of("unique", "property expandproperty first last skip"),
                "sort-object" => Of("unique descending", "property"),
                "measure-object" => Of("line word character", "property"),
                "group-object" => Of("noelement", "property"),
                "format-list" or "format-table" => Of("autosize hidetableheaders", "property"),
                "select-string" => Of("simplematch casesensitive list quiet allmatches notmatch", "path literalpath context pattern"),
                "get-content" => Of("raw", "path literalpath totalcount head first tail last encoding"),
                "get-filehash" => Of("", "path literalpath algorithm"),
                "expand-archive" => Of("force", "path literalpath destinationpath"),
                "new-item" => Of("force", "path itemtype type name value"),
                "set-content" or "out-file" or "add-content" => Of("force nonewline append", "path literalpath filepath encoding value inputobject"),
                _ => Of("", "")
            };
        }

        // Paths

        private static Value Joined(Value left, Value right)
        {
            if (left.Options == null || right.Options == null) return Value.Unknown;
            var all = left.Options.SelectMany(l => right.Options.Select(r => (l, r))).Select(p => p switch
            {
                // It gives an error and no path.
                ({ What: What.Null }, _) or (_, { What: What.Null }) => new Option(What.Null),
                ({ What: What.Text or What.Path, Items: [{ Length: > 0 } start] }, { What: What.Text or What.Path, Items: [{ Length: > 0 } end] }) => new(What.Text, start.TrimEnd('\\', '/') + "\\" + end.TrimStart('\\', '/')),
                _ => null
            }).ToList();
            return all.Any(o => o == null) ? Value.Unknown : Value.Any([new(all!)]);
        }

        /// <summary>One plain local path, without a way back, another name for the same file, or a part that Windows would change.</summary>
        private string Full(string text)
        {
            var path = text.Replace('/', '\\');
            if (path.StartsWith(@".\", StringComparison.Ordinal)) path = path[2..];
            if (path == ".") path = cwd;
            if (!System.IO.Path.IsPathFullyQualified(path))
            {
                if (path.Length == 0 || path[0] == '\\' || path.Contains(':')) throw new NotRead(CommandConcern.Outside);
                path = System.IO.Path.Combine(cwd, path);
            }
            if (path.Length > 3) path = path.TrimEnd('\\');
            if (!char.IsAsciiLetter(path[0]) || path.Length < 3 || path[1] != ':' || path.IndexOf(':', 2) >= 0 || path.AsSpan().ContainsAny("*?[]<>|\"`") || path.Any(char.IsControl)
                || path[3..].Split('\\').Any(p => p.Length == 0 && path.Length > 3 || p.EndsWith('.') || p.EndsWith(' ') || p.StartsWith('~'))) throw new NotRead();
            return path;
        }

        /// <summary>Names and attributes of something in the task's folder or around what it made. Not what is in a file.</summary>
        private void Look(Value value, bool lists = false)
        {
            if (Creates != null) return;
            if (value.Texts is not { } options) throw new NotRead();
            foreach (var path in options.SelectMany(o => o).Select(Full))
            {
                if (Owns(path) || !lists && Near(path)) continue;
                if (!IsInside(folder, path)) throw new NotRead(CommandConcern.Outside);
                if (lists && Secret().IsMatch(path[System.IO.Path.TrimEndingDirectorySeparator(folder).Length..])) throw new NotRead(CommandConcern.Secrets);
            }
        }

        private Value Found(Value value, What what)
        {
            Look(value);
            if (value.Options == null) return Value.Unknown;
            return Value.Any(value.Options.Select(o =>
            {
                if (o.What is not (What.Text or What.Path)) return o.What == What.Null ? Value.Null : Value.Unknown;
                string[] full;
                try { full = [.. o.Items.Select(Full)]; }
                catch (NotRead) when (Creates != null) { return Value.Unknown; }
                var found = Value.Of(new Option(what, full) { IsList = o.IsList });
                // Without the file there is no object, and a text with it would name something else.
                return full.All(p => (File.Exists(p) || Directory.Exists(p)) && !Removed.Any(r => Within(p, r))) ? found : Value.Any([found, Value.Null]);
            }));
        }

        private void Remove(Value value)
        {
            if (value.Texts is not { } options) throw new NotRead(CommandConcern.Deleting);
            foreach (var path in options.SelectMany(o => o).Select(Full))
                if (!Removed.Contains(path, StringComparer.OrdinalIgnoreCase)) Removed.Add(path);
        }

        internal static bool Within(string path, string folder) =>
            path.Equals(folder, StringComparison.OrdinalIgnoreCase) || path.StartsWith(folder + "\\", StringComparison.OrdinalIgnoreCase);

        // Other commands that only read go through the same list as a command on its own.

        private void Reads(string name, List<(Value Is, bool Dash)> arguments, bool piped)
        {
            var words = new List<Word> { new(name, false) };
            foreach (var (value, dash) in arguments) words.Add(new(value.Single is { Length: > 0 } text && !text.EndsWith('\\') ? text : throw new NotRead(), !dash));
            var adds = false;
            var (concern, operation) = Step(words, piped, "", new(folder, cwd) { Owns = Owns }, ref adds);
            if (concern != CommandConcern.None) throw new NotRead(concern);
            if (operation == "new-item") throw new NotRead(CommandConcern.Unknown);
            Operations.Add(operation);
        }

        private Value Git(List<(Value Is, bool Quoted)> arguments, bool piped)
        {
            if (Creates != null)
            {
                for (var i = 0; i < arguments.Count; i++)
                {
                    if (arguments[i].Is.Single == "archive") _archives = true;
                    if (!_archives || arguments[i].Is.Options is not { } options) continue;
                    if (arguments[i].Is.Single is "-o" or "--output" && i + 1 < arguments.Count) Create(arguments[i + 1].Is, true);
                    else Create(Value.Any([new(options.Where(o => o.Items is [var text] && text.StartsWith("--output=", StringComparison.Ordinal)).Select(o => new Option(What.Text, o.Items[0][9..])).ToList())]), true);
                }
                _archives = false;
                return Value.Unknown;
            }
            var words = new List<Word>();
            foreach (var (value, quoted) in arguments)
            {
                // Windows would hand some of these to Git as several arguments.
                if (value.Single is not { Length: > 0 } text || text.Contains('"') || text.EndsWith('\\') || !quoted && text[0] == '-' && text.AsSpan(1).ContainsAny('.', ':')) throw new NotRead();
                words.Add(new(text, quoted));
            }
            if (words is [{ Text: "--no-optional-locks", Quoted: false }, .. var others]) words = others;
            var adds = false;
            var (concern, operation) = piped ? (CommandConcern.Unclear, "") : SafeCommand.Git(words, new(folder, cwd), ref adds);
            if (concern != CommandConcern.None || operation is "git add" or "git commit") throw new NotRead(concern == CommandConcern.None ? CommandConcern.Unknown : concern);
            Operations.Add(operation);
            return Value.Unknown;
        }
        private bool _archives;

        // What a command creates

        private void CreatedBy(string name, Dictionary<string, Value> options, List<Value> plain, Func<string[], Value?> option, Func<int, Value?> path)
        {
            switch (name)
            {
                case "new-item" when option(["itemtype", "type"])?.Single?.ToLowerInvariant() is { } type && !options.ContainsKey("name") && path(0) is { } target && type is "directory" or "file":
                    Create(target, type == "file");
                    break;
                case "expand-archive" when (option(["destinationpath"]) ?? plain.ElementAtOrDefault(options.ContainsKey("path") || options.ContainsKey("literalpath") ? 0 : 1)) is { } target: Create(target, false); break;
                case "mkdir" or "md" when plain is [var target]: Create(target, false); break;
                case "set-content" or "out-file" when (option(["filepath"]) ?? path(0)) is { } target: Create(target, true); break;
                // What follows is somewhere else.
                case "set-location" or "push-location" or "pop-location" or "cd" or "sl" or "pushd" or "popd" or "chdir": _moved = true; break;
            }
        }

        private Value Create(Value value, bool file)
        {
            if (value.Options == null) return Value.Unknown;
            return value.Each(o =>
            {
                if (o is not { What: What.Text or What.Path, Items: [var text] } || _moved && !Path.IsPathFullyQualified(text)) return null;
                string full;
                try { full = Full(text); }
                catch (NotRead) { return null; }
                var (parent, name) = (Path.GetDirectoryName(full), Path.GetFileName(full));
                // A name that is only partly known needs enough of its own to be told from others.
                if (parent == null || parent.Any(c => c is >= Hex and <= Sign) || name.Count(c => c is >= Hex and <= Sign) is > 0 and < 6) return null;
                Creates!.Add(new(parent, name, file));
                return new(What.File, full);
            });
        }
    }

    // Labels

    /// <summary>A command without the parts that only look like secrets: whether a .git folder exists, and the instructions of a skill.</summary>
    private static string WithoutLookalikes(string command) => SkillFile().Replace(RepositoryCheck().Replace(command, "Test-Path "), "skill");

    [GeneratedRegex(@"\bTest-Path(\s+-(Literal)?Path)?\s+(\(Join-Path\s+[^()\s]+\s+(?<q>\\?['""]?)\.git\k<q>\)|(?<r>\\?['""]?)[^'""\s;|()]*[\\/]?\.git\k<r>)(?=[\s;|)}'""]|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RepositoryCheck();
    [GeneratedRegex(@"[\\/]\.(codex|claude)[\\/]+skills[\\/]+(?!\.\.)([\w-]+[\\/]+)*[\w-]+\.(py|ps1|md)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SkillFile();
}
