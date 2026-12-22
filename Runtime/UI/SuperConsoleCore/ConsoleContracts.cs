using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using Unity.Scripting.LifecycleManagement;

namespace SuperConsole
{
    public enum ConsoleOrigin { InGame, Cli }
    public enum ConsoleScope { Local, Authority }

    [Flags]
    public enum ConsoleCommandFlags { None = 0, DevelopmentOnly = 1, Cheat = 2 }

    /// <summary>Issued by the trusted host. Origin is provenance, never permission.</summary>
    public sealed class ConsoleExecutionContext
    {
        public ConsoleExecutionContext(ConsoleOrigin origin, bool isDevelopment, bool isAuthority,
            bool cheatsEnabled, string targetId = null)
        {
            if (origin != ConsoleOrigin.InGame && origin != ConsoleOrigin.Cli)
                throw new ArgumentOutOfRangeException(nameof(origin));
            Origin = origin;
            IsDevelopment = isDevelopment;
            IsAuthority = isAuthority;
            CheatsEnabled = cheatsEnabled;
            TargetId = targetId;
        }

        public ConsoleOrigin Origin { get; }
        public bool IsDevelopment { get; }
        public bool IsAuthority { get; }
        public bool CheatsEnabled { get; }
        public string TargetId { get; }
    }

    /// <summary>Immutable result; the 4096-character budget includes code, message, keys and values.</summary>
    public sealed class ConsoleCommandResult
    {
        public const int MaxCharacters = 4096;
        public const int MaxDataEntries = 64;
        [NoAutoStaticsCleanup]
        private static readonly IReadOnlyDictionary<string, string> EmptyData =
            new ReadOnlyDictionary<string, string>(new Dictionary<string, string>());

        private ConsoleCommandResult(bool success, string code, string message,
            IReadOnlyDictionary<string, string> data)
        {
            Success = success;
            Code = code;
            Message = message;
            Data = data;
        }

        public bool Success { get; }
        public string Code { get; }
        public string Message { get; }
        public IReadOnlyDictionary<string, string> Data { get; }

        public static ConsoleCommandResult Ok(string message, IDictionary<string, string> data = null)
        {
            return Create(true, "ok", message, data);
        }

        public static ConsoleCommandResult Error(string code, string message)
            => Error(code, message, null);

        public static ConsoleCommandResult Error(string code, string message, IDictionary<string, string> data)
        {
            return Create(false, string.IsNullOrWhiteSpace(code) ? "error" : code, message, data);
        }

        private static ConsoleCommandResult Create(bool success, string code, string message,
            IDictionary<string, string> data)
        {
            message = message ?? string.Empty;
            int remaining = MaxCharacters;
            if (!Consume(code.Length, ref remaining) || !Consume(message.Length, ref remaining))
                return LimitError();
            if (data == null || data.Count == 0)
                return new ConsoleCommandResult(success, code, message, EmptyData);
            if (data.Count > MaxDataEntries)
                return LimitError();

            var snapshot = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (KeyValuePair<string, string> entry in data)
            {
                string value = entry.Value ?? string.Empty;
                if (entry.Key == null || snapshot.Count >= MaxDataEntries ||
                    !Consume(entry.Key.Length, ref remaining) || !Consume(value.Length, ref remaining))
                    return LimitError();
                snapshot.Add(entry.Key, value);
            }
            return new ConsoleCommandResult(success, code, message,
                new ReadOnlyDictionary<string, string>(snapshot));
        }

        private static bool Consume(int count, ref int remaining)
        {
            if (count > remaining) return false;
            remaining -= count;
            return true;
        }

        private static ConsoleCommandResult LimitError()
        {
            return new ConsoleCommandResult(false, "result_limit",
                "Handler result exceeded the character or data-entry limit; prior effects are not rolled back.",
                EmptyData);
        }
    }

    public sealed class ConsoleExecutionResult
    {
        internal ConsoleExecutionResult(string requestId, bool success, string code, string message,
            IList<ConsoleCommandResult> results)
        {
            RequestId = requestId;
            Success = success;
            Code = code;
            Message = message;
            Results = new ReadOnlyCollection<ConsoleCommandResult>(new List<ConsoleCommandResult>(results));
        }

        public string RequestId { get; }
        public bool Success { get; }
        public string Code { get; }
        public string Message { get; }
        public IReadOnlyList<ConsoleCommandResult> Results { get; }
    }

    public sealed class ConsoleCommandInfo
    {
        internal ConsoleCommandInfo(string name, string description, string usage,
            ConsoleScope scope, ConsoleCommandFlags flags)
        {
            Name = name;
            Description = description;
            Usage = usage;
            Scope = scope;
            Flags = flags;
        }

        public string Name { get; }
        public string Description { get; }
        public string Usage { get; }
        public ConsoleScope Scope { get; }
        public ConsoleCommandFlags Flags { get; }
    }
}
