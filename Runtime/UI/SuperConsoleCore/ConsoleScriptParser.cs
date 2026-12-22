using System;
using System.Collections.Generic;
using System.Text;

namespace SuperConsole
{
    internal sealed class ConsoleStatement
    {
        internal ConsoleStatement(List<string> tokens)
        {
            Name = tokens[0];
            Arguments = tokens.GetRange(1, tokens.Count - 1).AsReadOnly();
        }

        internal string Name { get; }
        internal IReadOnlyList<string> Arguments { get; }
    }

    /// <summary>Tokenizes a complete root before any handler can observe it. No evaluation or expansion.</summary>
    internal static class ConsoleScriptParser
    {
        internal const int MaxInputCharacters = 4096;
        internal const int MaxStatements = 16;
        internal const int MaxTokens = 64;

        internal static bool TryParse(string input, out List<ConsoleStatement> statements,
            out ConsoleCommandResult error)
        {
            statements = new List<ConsoleStatement>();
            error = null;
            if (input == null)
                return Fail("invalid_input", "Input cannot be null.", out error);
            if (input.Length > MaxInputCharacters)
                return Fail("input_limit", "Input exceeds 4096 characters.", out error);

            var tokens = new List<string>();
            var token = new StringBuilder();
            bool quoted = false;
            bool started = false;
            for (int i = 0; i < input.Length; i++)
            {
                char c = input[i];
                if (c == '\0')
                    return Fail("invalid_input", "NUL is not allowed in console input.", out error);
                if (quoted)
                {
                    if (c == '"') quoted = false;
                    else if (c == '\\')
                    {
                        if (i + 1 >= input.Length || (input[i + 1] != '"' && input[i + 1] != '\\'))
                            return Fail("invalid_escape", "Invalid quoted escape at character " + (i + 1) + ".", out error);
                        token.Append(input[++i]);
                    }
                    else token.Append(c);
                    continue;
                }

                if (c == '"')
                {
                    quoted = true;
                    started = true;
                }
                else if (c == ';' || c == '\r' || c == '\n' || char.IsWhiteSpace(c))
                {
                    if (!FinishToken(tokens, token, ref started, out error)) return false;
                    if (c == ';' || c == '\r' || c == '\n')
                    {
                        if (!FinishStatement(statements, tokens, out error)) return false;
                    }
                }
                else
                {
                    token.Append(c);
                    started = true;
                }
            }

            if (quoted) return Fail("unterminated_quote", "Input contains an unterminated double quote.", out error);
            if (!FinishToken(tokens, token, ref started, out error)) return false;
            if (!FinishStatement(statements, tokens, out error)) return false;
            if (statements.Count == 0) return Fail("empty_input", "Input contains no commands.", out error);
            return true;
        }

        private static bool FinishToken(List<string> tokens, StringBuilder token, ref bool started,
            out ConsoleCommandResult error)
        {
            error = null;
            if (!started) return true;
            if (tokens.Count >= MaxTokens)
                return Fail("token_limit", "A statement exceeds 64 tokens, including its command name.", out error);
            tokens.Add(token.ToString());
            token.Clear();
            started = false;
            return true;
        }

        private static bool FinishStatement(List<ConsoleStatement> statements, List<string> tokens,
            out ConsoleCommandResult error)
        {
            error = null;
            if (tokens.Count == 0) return true;
            if (statements.Count >= MaxStatements)
                return Fail("statement_limit", "Input exceeds 16 statements.", out error);
            if (string.IsNullOrWhiteSpace(tokens[0]))
                return Fail("invalid_command", "A command name cannot be empty or whitespace.", out error);
            statements.Add(new ConsoleStatement(tokens));
            tokens.Clear();
            return true;
        }

        private static bool Fail(string code, string message, out ConsoleCommandResult error)
        {
            error = ConsoleCommandResult.Error(code, message);
            return false;
        }
    }
}
