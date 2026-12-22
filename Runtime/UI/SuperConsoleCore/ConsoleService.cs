using System;
using System.Collections.Generic;
using System.Text;

namespace SuperConsole
{
    /// <summary>Synchronous service. The host owns threading and supplies trusted execution contexts.</summary>
    public sealed class ConsoleService
    {
        private sealed class Registration : IDisposable
        {
            internal ConsoleCommandInfo Info;
            internal int MinArgs;
            internal int MaxArgs;
            internal Func<ConsoleExecutionContext, IReadOnlyList<string>, ConsoleCommandResult> Handler;
            internal ConsoleService Owner;

            public void Dispose()
            {
                ConsoleService owner = Owner;
                if (owner == null) return;
                Owner = null;
                if (owner._commands.TryGetValue(Info.Name, out Registration current) && ReferenceEquals(current, this)
                    && owner._commands.Remove(Info.Name))
                    owner.InvalidateCatalogs();
            }
        }

        private readonly Dictionary<string, Registration> _commands =
            new Dictionary<string, Registration>(StringComparer.OrdinalIgnoreCase);
        // Metadata and policy are immutable. Only registration mutations invalidate these
        // eight snapshots; origin and target are provenance, never permission inputs.
        private readonly IReadOnlyList<ConsoleCommandInfo>[] _catalogs = new IReadOnlyList<ConsoleCommandInfo>[8];
        private bool _executing, _closed;
        internal bool IsExecuting => _executing;
        internal void Close() { _closed = true; }

        public ConsoleService()
        {
            Register("help", "List permitted commands or describe one command.", "help [command]", 0, 1,
                ConsoleScope.Local, ConsoleCommandFlags.None, Help);
            Register("find", "Find permitted commands by name or description.", "find <text>", 1, 1,
                ConsoleScope.Local, ConsoleCommandFlags.None, Find);
            Register("echo", "Print literal arguments without evaluating them.", "echo [text ...]", 0, 63,
                ConsoleScope.Local, ConsoleCommandFlags.None,
                (context, arguments) => ConsoleCommandResult.Ok(string.Join(" ", arguments)));
        }

        public IDisposable Register(string name, string description, string usage, int minArgs, int maxArgs,
            ConsoleScope scope, ConsoleCommandFlags flags,
            Func<ConsoleExecutionContext, IReadOnlyList<string>, ConsoleCommandResult> handler)
        {
            if (_closed) throw new ObjectDisposedException(nameof(ConsoleService));
            if (!ValidName(name))
                throw new ArgumentException("Use a 1-64 character ASCII name starting with a letter; remaining characters may be letters, digits, '.', '_' or '-'.", nameof(name));
            if (handler == null) throw new ArgumentNullException(nameof(handler));
            if (minArgs < 0 || minArgs > 63) throw new ArgumentOutOfRangeException(nameof(minArgs));
            if (maxArgs < minArgs || maxArgs > 63) throw new ArgumentOutOfRangeException(nameof(maxArgs));
            if (scope != ConsoleScope.Local && scope != ConsoleScope.Authority)
                throw new ArgumentOutOfRangeException(nameof(scope));
            if ((flags & ~(ConsoleCommandFlags.DevelopmentOnly | ConsoleCommandFlags.Cheat)) != 0)
                throw new ArgumentOutOfRangeException(nameof(flags));
            description = description ?? string.Empty;
            usage = usage ?? string.Empty;
            if (description.Length > 1024) throw new ArgumentException("Description exceeds 1024 characters.", nameof(description));
            if (usage.Length > 1024) throw new ArgumentException("Usage exceeds 1024 characters.", nameof(usage));
            if (_commands.ContainsKey(name)) throw new ArgumentException("Command is already registered: " + name, nameof(name));

            var registration = new Registration
            {
                Owner = this,
                Info = new ConsoleCommandInfo(name.ToLowerInvariant(), description, usage, scope, flags),
                MinArgs = minArgs,
                MaxArgs = maxArgs,
                Handler = handler
            };
            _commands.Add(registration.Info.Name, registration);
            InvalidateCatalogs();
            return registration;
        }

        public ConsoleExecutionResult Execute(string input, ConsoleExecutionContext context, string requestId = null)
        {
            var results = new List<ConsoleCommandResult>();
            if (requestId != null && !ValidRequestId(requestId))
                return Failed(Guid.NewGuid().ToString("N"),
                    ConsoleCommandResult.Error("invalid_request_id", "Request ID must contain 1-128 printable ASCII characters."), results);
            requestId = requestId ?? Guid.NewGuid().ToString("N");
            if (context == null)
                return Failed(requestId, ConsoleCommandResult.Error("invalid_context", "A trusted execution context is required."), results);
            if (_executing)
                return Failed(requestId, ConsoleCommandResult.Error("reentrant_execution", "Nested execution on this service is not supported."), results);
            if (!ConsoleScriptParser.TryParse(input, out List<ConsoleStatement> statements, out ConsoleCommandResult parseError))
                return Failed(requestId, parseError, results);

            _executing = true;
            try
            {
                foreach (ConsoleStatement statement in statements)
                {
                    ConsoleCommandResult result = Dispatch(statement, context);
                    results.Add(result);
                    if (!result.Success) return Failed(requestId, result, results);
                }
                return new ConsoleExecutionResult(requestId, true, "ok",
                    "Executed " + results.Count + " command(s).", results);
            }
            finally
            {
                _executing = false;
            }
        }

        public IReadOnlyList<ConsoleCommandInfo> GetCatalog(ConsoleExecutionContext context)
        {
            if (context == null) throw new ArgumentNullException(nameof(context));
            int policy = (context.IsDevelopment ? 1 : 0) | (context.IsAuthority ? 2 : 0)
                | (context.CheatsEnabled ? 4 : 0);
            IReadOnlyList<ConsoleCommandInfo> cached = _catalogs[policy];
            if (cached != null) return cached;

            // Allocate exactly the permitted size, including highly restricted catalogs.
            int count = 0;
            foreach (Registration registration in _commands.Values)
                if (GetDenial(registration.Info, context) == Denial.None) count++;
            var catalog = new ConsoleCommandInfo[count];
            int index = 0;
            foreach (Registration registration in _commands.Values)
                if (GetDenial(registration.Info, context) == Denial.None) catalog[index++] = registration.Info;
            Array.Sort(catalog, (left, right) => StringComparer.Ordinal.Compare(left.Name, right.Name));
            cached = Array.AsReadOnly(catalog);
            _catalogs[policy] = cached;
            return cached;
        }

        private void InvalidateCatalogs()
        {
            // Drop our references, never mutate snapshots held by existing callers.
            Array.Clear(_catalogs, 0, _catalogs.Length);
        }

        private ConsoleCommandResult Dispatch(ConsoleStatement statement, ConsoleExecutionContext context)
        {
            if (_closed) return ConsoleCommandResult.Error("service_closed", "The console session is closed; earlier effects remain.");
            if (!_commands.TryGetValue(statement.Name, out Registration registration))
                return ConsoleCommandResult.Error("unknown_command", "Command is not registered.");
            ConsoleCommandResult denial = Denied(registration.Info, context);
            if (denial != null) return denial;
            if (statement.Arguments.Count < registration.MinArgs || statement.Arguments.Count > registration.MaxArgs)
                return ConsoleCommandResult.Error("argument_count", "Usage: " + registration.Info.Usage);

            try
            {
                return registration.Handler(context, statement.Arguments) ??
                    ConsoleCommandResult.Error("invalid_result", "Command handler returned no result.");
            }
            catch (Exception exception)
            {
                // Avoid leaking a handler's exception text, stack or values into either transport.
                return ConsoleCommandResult.Error("handler_exception",
                    "Command '" + registration.Info.Name + "' threw " + exception.GetType().Name +
                    "; prior effects are not rolled back.");
            }
        }

        private enum Denial { None, Development, Authority, Cheats }

        private static Denial GetDenial(ConsoleCommandInfo info, ConsoleExecutionContext context)
        {
            if ((info.Flags & ConsoleCommandFlags.DevelopmentOnly) != 0 && !context.IsDevelopment)
                return Denial.Development;
            if (info.Scope == ConsoleScope.Authority && !context.IsAuthority)
                return Denial.Authority;
            if ((info.Flags & ConsoleCommandFlags.Cheat) != 0 && !context.CheatsEnabled)
                return Denial.Cheats;
            return Denial.None;
        }

        private static ConsoleCommandResult Denied(ConsoleCommandInfo info, ConsoleExecutionContext context)
        {
            switch (GetDenial(info, context))
            {
                case Denial.Development:
                    return ConsoleCommandResult.Error("development_only", "Command requires a development environment.");
                case Denial.Authority:
                    return ConsoleCommandResult.Error("authority_required", "Command requires game authority.");
                case Denial.Cheats:
                    return ConsoleCommandResult.Error("cheats_disabled", "Command requires session cheat permission.");
                default:
                    return null;
            }
        }

        private ConsoleCommandResult Help(ConsoleExecutionContext context, IReadOnlyList<string> arguments)
        {
            if (arguments.Count == 0) return ListCommands(context, null);
            if (!_commands.TryGetValue(arguments[0], out Registration registration) || GetDenial(registration.Info, context) != Denial.None)
                return ConsoleCommandResult.Error("unknown_command", "No permitted command matches that name.");
            ConsoleCommandInfo info = registration.Info;
            return ConsoleCommandResult.Ok(info.Usage + "\n" + info.Description);
        }

        private ConsoleCommandResult Find(ConsoleExecutionContext context, IReadOnlyList<string> arguments)
        {
            return ListCommands(context, arguments[0]);
        }

        private ConsoleCommandResult ListCommands(ConsoleExecutionContext context, string search)
        {
            var text = new StringBuilder();
            const string suffix = "\n[More matches omitted; narrow with find.]";
            int available = ConsoleCommandResult.MaxCharacters - 2 - suffix.Length;
            foreach (ConsoleCommandInfo info in GetCatalog(context))
            {
                if (search != null && info.Name.IndexOf(search, StringComparison.OrdinalIgnoreCase) < 0 &&
                    info.Description.IndexOf(search, StringComparison.OrdinalIgnoreCase) < 0) continue;
                string line = (text.Length == 0 ? string.Empty : "\n") + info.Name + " - " + info.Description;
                if (line.Length > available - text.Length)
                {
                    text.Append(suffix);
                    break;
                }
                text.Append(line);
            }
            return ConsoleCommandResult.Ok(text.Length == 0 ? "No permitted commands matched." : text.ToString());
        }

        private static ConsoleExecutionResult Failed(string requestId, ConsoleCommandResult failure,
            IList<ConsoleCommandResult> results)
        {
            return new ConsoleExecutionResult(requestId, false, failure.Code, failure.Message, results);
        }

        private static bool ValidName(string name)
        {
            if (string.IsNullOrEmpty(name) || name.Length > 64 || !AsciiLetter(name[0])) return false;
            for (int i = 1; i < name.Length; i++)
            {
                char c = name[i];
                if (!AsciiLetter(c) && !(c >= '0' && c <= '9') && c != '.' && c != '_' && c != '-') return false;
            }
            return true;
        }

        private static bool ValidRequestId(string requestId)
        {
            if (requestId.Length == 0 || requestId.Length > 128) return false;
            foreach (char value in requestId)
                if (value < ' ' || value > '~') return false;
            return true;
        }

        private static bool AsciiLetter(char value)
        {
            return (value >= 'a' && value <= 'z') || (value >= 'A' && value <= 'Z');
        }
    }
}
