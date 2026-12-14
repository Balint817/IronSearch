using IronPython.Runtime;
using IronPython.Runtime.Exceptions;
using Microsoft.Scripting;
using Microsoft.Scripting.Hosting;
using System.Collections.ObjectModel;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;

namespace PythonExpressionManager
{
    public sealed class CompiledScript
    {
        static CompiledScript()
        {
            var assembly = typeof(TraceBack).Assembly;
            pythonAwareExceptionType = assembly.GetTypes().First(x => x.FullName == "IronPython.Runtime.Exceptions.IPythonAwareException");
            baseExceptionGetterMethod = pythonAwareExceptionType.GetMethod("get_PythonException", BindingFlags.Public | BindingFlags.Instance)!;
            extractMethod = typeof(TraceBack).GetMethod("Extract", BindingFlags.NonPublic | BindingFlags.Instance) ?? throw new NullReferenceException();
        }
        private const string args = "____";
        private const string kwargs = "_____";
        private const string f1 = "______";
        private const string f2 = "_______";
        private const string searchExpressionName = "<expression>";
        private static readonly Regex identifierRegex = new(@"[A-Za-z_][A-Za-z0-9_]*", RegexOptions.Compiled);
        internal dynamic Function;
        private static readonly Type pythonAwareExceptionType;
        private static readonly MethodInfo baseExceptionGetterMethod;
        private static readonly MethodInfo extractMethod;
        internal CompiledScript(string body, ScriptExecutor instance)
        {
            // a search box is a single line, and newlines are legal inside the parentheses below anyway
            body = body.Replace('\r', ' ').Replace('\n', ' ');

            // Check the user's text on its own first, so that syntax errors point into what they typed
            // and so that something like "1) or (2" cannot break out of the generated wrapper.
            if (!string.IsNullOrWhiteSpace(body))
            {
                instance.Engine.CreateScriptSourceFromString(body, searchExpressionName, SourceCodeKind.Expression).Compile();
            }

            var registered = instance.RegisteredKeys;

            // The whole tag table is shared by every evaluation, but a tag helper bound to the current song is
            // only generated for the names the expression actually mentions.
            var tags = new PythonDictionary();
            foreach (var item in registered)
            {
                tags[item.Key] = item.Value.Function;
            }

            var used = new HashSet<string>();
            foreach (Match m in identifierRegex.Matches(body))
            {
                if (registered.ContainsKey(m.Value))
                {
                    used.Add(m.Value);
                }
            }

            var scriptBuilder = new StringBuilder();
            scriptBuilder.AppendLine($"def {f2}({instance.BaseDictName}):");
            scriptBuilder.AppendLine("\ttrue = True");
            scriptBuilder.AppendLine("\tfalse = False");
            scriptBuilder.AppendLine("\tnone = None");
            scriptBuilder.AppendLine($"\tdef {f1}({instance.ArgumentName}):");
            foreach (var key in used)
            {
                scriptBuilder.AppendLine($"\t\t{key} = lambda *{args}, **{kwargs}: {instance.BaseDictName}['{key}']({instance.ArgumentName}, {instance.BaseDictName}, *{args}, **{kwargs})");
            }
            scriptBuilder.AppendLine($"\t\treturn ({body})");
            scriptBuilder.AppendLine($"\treturn {f1}");

            var source = instance.Engine.CreateScriptSourceFromString(scriptBuilder.ToString(), searchExpressionName, SourceCodeKind.File);
            var scope = instance.Engine.CreateScope();

            source.Execute(scope);
            Function = scope.GetVariable(f2)(tags);
        }

        public static bool TryConvertException(Exception wrappedEx, ScriptEngine? engine)
        {
            switch (wrappedEx)
            {
                case SyntaxErrorException syntaxEx:
                    return HandleSyntaxError(syntaxEx);

                case UnboundNameException nameEx:
                    throw new PythonException($"NameError: {nameEx.Message}{SuggestName(nameEx.Message, engine)}");

                //case MissingMemberException memberEx:
                //    throw new PythonException($"AttributeError: {memberEx.Message}", memberEx);

                //case KeyNotFoundException keyEx:
                //    throw new PythonException($"KeyError: {keyEx.Message}", keyEx);

                //case IndexOutOfRangeException indexEx:
                //case ArgumentOutOfRangeException argOutEx:
                //    throw new PythonException($"IndexError: {wrappedEx.Message}", wrappedEx);

                //case DivideByZeroException divEx:
                //    throw new PythonException($"ZeroDivisionError: {divEx.Message}", divEx);

                //case InvalidCastException castEx:
                //    throw new PythonException($"TypeError: {castEx.Message}", castEx);

                //case FormatException formatEx:
                //    throw new PythonException($"ValueError: {formatEx.Message}", formatEx);

                //case ArgumentException argEx:
                //    throw new PythonException($"ValueError/TypeError: {argEx.Message}", argEx);

                //case ImportException importEx:
                //    throw new PythonException($"ImportError: {importEx.Message}", importEx);

                //case NullReferenceException nullEx:
                //    throw new PythonException($"AttributeError: {nullEx.Message} (often caused by a None/null value)", nullEx);

                default:
                    if (engine != null)
                    {
                        var exceptionOperations = engine.GetService<ExceptionOperations>();
                        var formatted = exceptionOperations.FormatException(wrappedEx);
                        if (!string.IsNullOrEmpty(formatted))
                        {
                            var formatSplit = formatted.Split('\n');
                            if (!formatSplit.Any(x => x.Split(":", 2) is string[] t && t.Length == 2 && t[0].Contains("Exception")))
                            {
                                var sb = new StringBuilder();
                                int i = 0;
                                if (formatSplit[0].StartsWith("Traceback (most recent call last):", StringComparison.Ordinal))
                                {
                                    i++;
                                    while (i < formatSplit.Length && formatSplit[i] is var current && (current.Length == 0 || char.IsWhiteSpace(current[0])))
                                    {
                                        i++;
                                    }
                                }
                                for (; i < formatSplit.Length; i++)
                                {
                                    sb.AppendLine(formatSplit[i]);
                                }

                                if (wrappedEx.TryGetNativeTrace(out var nativeTrace))
                                {
                                    sb.AppendLine(nativeTrace);
                                }

                                throw new PythonException(sb.ToString());
                            }

                        }
                    }
                    return false;
            }
        }

        private static string SuggestName(string message, ScriptEngine? engine)
        {
            var match = Regex.Match(message, "'([^']+)'");
            if (!match.Success || engine is null || !ScriptExecutor.TryGetExecutor(engine, out var executor))
            {
                return string.Empty;
            }
            var best = executor!.RegisteredKeys.Keys.ClosestMatch(match.Groups[1].Value);
            return best is null ? string.Empty : $". Did you mean '{best}'?";
        }

        private static bool HandleSyntaxError(SyntaxErrorException ex)
        {
            var message = new StringBuilder();
            message.AppendLine($"SyntaxError: {ex.Message}");

            var codeLine = ex.GetCodeLine();

            if (!string.IsNullOrEmpty(codeLine) && ex.Column >= 1 && ex.Column <= codeLine.Length + 1)
            {
                message.AppendLine($"in {searchExpressionName}, Column: {ex.Column}");
                message.AppendLine("\t" + codeLine);
                message.AppendLine("\t" + new string(' ', ex.Column - 1) + "^ here");

                // The expression is Python, so people used to other languages trip over the same few things.
                if (codeLine.Contains("&&"))
                {
                    message.AppendLine("Hint: use 'and' instead of '&&'.");
                }
                if (codeLine.Contains("||"))
                {
                    message.AppendLine("Hint: use 'or' instead of '||'.");
                }
                if (Regex.IsMatch(codeLine, @"!(?!=)"))
                {
                    message.AppendLine("Hint: use 'not' instead of '!'.");
                }
            }
            else
            {
                message.AppendLine($"in {searchExpressionName}, Column: {ex.Column}");
                message.AppendLine("<failed to recover information>");
            }

            throw new PythonException(message.ToString(), ex);
        }
    }
}
