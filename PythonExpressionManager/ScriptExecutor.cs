using IronPython.Hosting;
using IronPython.Runtime;
using IronPython.Runtime.Operations;
using Microsoft.Scripting.Hosting;
using System.Collections.ObjectModel;
using System.Runtime.CompilerServices;

namespace PythonExpressionManager
{

    public delegate dynamic WrappableCLRDelegate(dynamic input, Dictionary<string, dynamic> tagDict, dynamic[] varArgs, Dictionary<string, dynamic> varKwargs);
    public delegate dynamic WrappedCLRDelegate(dynamic input, PythonDictionary tagDict, PythonTuple varArgs, PythonDictionary varKwargs);

    public class ScriptExecutor
    {
        public readonly ScriptEngine Engine;

        private dynamic CLRScriptGenerator;
        public Script FromDelegate(WrappableCLRDelegate del, int priority = (int)Priorities.CustomCLR)
        {
            return new Script(CLRScriptGenerator(FromUnwrapped(del)), priority);
        }
        public Script FromDelegate(WrappedCLRDelegate del, int priority = (int)Priorities.CustomCLR)
        {
            return new Script(CLRScriptGenerator(del), priority);
        }
        public WrappedCLRDelegate FromUnwrapped(WrappableCLRDelegate del)
        {
            dynamic F(dynamic input, PythonDictionary tagDictBoxed, PythonTuple varArgsBoxed, PythonDictionary varKwargsBoxed)
            {
                ArgumentNullException.ThrowIfNull(input, nameof(input));
                ArgumentNullException.ThrowIfNull(tagDictBoxed, nameof(tagDictBoxed));
                ArgumentNullException.ThrowIfNull(varArgsBoxed, nameof(varArgsBoxed));
                ArgumentNullException.ThrowIfNull(varKwargsBoxed, nameof(varKwargsBoxed));

                var tagDict = _tagDictCopies.GetValue(tagDictBoxed, static boxed => boxed.ToDictionary(x => (string)x.Key, x => (dynamic)x.Value));
                var varArgs = varArgsBoxed!.ToArray<dynamic>();
                var varKwargs = varKwargsBoxed.ToDictionary(x => (string)x.Key, x => (dynamic)x.Value);
                return del(input, tagDict, varArgs, varKwargs);
            }
            return F;
        }
        // Every compiled script shares one tag dictionary, so the managed copy only has to be made once per script.
        private static readonly ConditionalWeakTable<PythonDictionary, Dictionary<string, dynamic>> _tagDictCopies = new();

        // lets CompiledScript find the registered tags from nothing but the engine (for "did you mean" hints)
        private static readonly ConditionalWeakTable<ScriptEngine, ScriptExecutor> _executors = new();
        internal static bool TryGetExecutor(ScriptEngine engine, out ScriptExecutor? executor) => _executors.TryGetValue(engine, out executor);

        public string ArgumentName { get; private set; }
        public string BaseDictName { get; private set; }

        private static readonly Dictionary<string, object> _options = new()
            {
                { "PrivateBinding", true }
            };
        public ScriptExecutor(ILogger? logger = null, string argumentName = "arg", string baseDictName = "tags")
        {
            Engine = Python.CreateEngine(_options);
            _executors.Add(Engine, this);

            var scope = Engine.CreateScope();

            var script = Engine.CreateScriptSourceFromString("f2 = lambda f: (lambda arg, tagDict, *args, **kwargs: f(arg, tagDict, args, kwargs))");

            script.Execute(scope);

            CLRScriptGenerator = scope.GetVariable("f2");




            if (argumentName == baseDictName)
            {
                throw new ArgumentException("argument name and base dict name cannot match");
            }
            if (!argumentName.IsValidVariableName(this))
            {
                throw new ArgumentException("invalid argument name", nameof(argumentName));
            }
            ArgumentName = argumentName;


            if (!baseDictName.IsValidVariableName(this))
            {
                throw new ArgumentException("invalid base dict name", nameof(baseDictName));
            }
            BaseDictName = baseDictName;

            Scripts = new();

            KeyAliases = new();

            _registeredKeys = new();

            Logger = logger ??= new ConsoleLogger();
        }
        public readonly ILogger Logger;
        public bool Evaluate(dynamic data, string input)
        {
            return Evaluate(data, new CompiledScript(input, this));
        }
        public bool Evaluate(dynamic data, CompiledScript input)
        {
            return PythonOps.IsTrue(EvaluateObject(data, input));
        }
        public dynamic EvaluateObject(dynamic data, string input)
        {
            return EvaluateObject(data, new CompiledScript(input, this));
        }

        public dynamic EvaluateObject(dynamic data, CompiledScript input)
        {
            return input.Function(data);
        }

        public CompiledScript Compile(string input)
        {
            return new CompiledScript(input, this);
        }

        // Everything below mutates or reads the registry. The user script watcher runs on its own thread,
        // so all access goes through this lock, and RefreshScripts publishes a fresh dictionary
        // instead of editing the one that searches are reading.
        private readonly object _gate = new();

        private bool TryRegisterScriptInternal(string key, Script script, bool refresh = true)
        {
            ArgumentNullException.ThrowIfNull(key, nameof(key));
            ArgumentNullException.ThrowIfNull(script, nameof(script));

            if (!key.IsValidVariableName(this))
            {
                return false;
            }
            lock (_gate)
            {
                if (!Scripts.TryGetValue(key, out var l))
                {
                    Scripts[key] = l = new();
                }
                l.Add(script);
                if (refresh)
                {
                    RefreshScripts();
                }
            }
            return true;
        }
        public bool TryRegisterScript(string key, Script script) => TryRegisterScriptInternal(key, script);

        private void RegisterScriptInternal(string key, Script script, bool refresh = true)
        {
            if (!TryRegisterScriptInternal(key, script, refresh))
            {
                throw new ArgumentException("illegal variable name", nameof(key));
            }
        }
        public void RegisterScript(string key, Script script) => RegisterScriptInternal(key, script);

        private bool RemoveScriptWithKeyInternal(string key, Script script, bool refresh = true)
        {
            ArgumentNullException.ThrowIfNull(key, nameof(key));
            ArgumentNullException.ThrowIfNull(script, nameof(script));
            lock (_gate)
            {
                if (!Scripts.TryGetValue(key, out var scripts))
                {
                    return false;
                }
                if (!scripts.Remove(script))
                {
                    return false;
                }
                if (scripts.Count == 0)
                {
                    RemoveKeyInternal(key, refresh);
                }
                else if (refresh)
                {
                    RefreshScripts();
                }
                return true;
            }
        }
        public bool RemoveScriptWithKey(string key, Script script) => RemoveScriptWithKeyInternal(key, script);

        public bool RemoveScriptInternal(Script script, bool refresh = true)
        {
            ArgumentNullException.ThrowIfNull(script, nameof(script));
            lock (_gate)
            {
                bool result = false;
                var removeKeys = new List<string>();
                foreach (var item in Scripts)
                {
                    while (item.Value.Remove(script))
                    {
                        result = true;
                    }
                    if (item.Value.Count == 0)
                    {
                        removeKeys.Add(item.Key);
                    }
                }
                foreach (var key in removeKeys)
                {
                    Scripts.Remove(key);
                }
                if (result && refresh)
                {
                    RefreshScripts();
                }
                return result;
            }
        }
        public bool RemoveScript(Script script) => RemoveScriptInternal(script);

        public bool RemoveKeyInternal(string key, bool refresh = true)
        {
            ArgumentNullException.ThrowIfNull(key, nameof(key));
            lock (_gate)
            {
                var result = Scripts.Remove(key);
                if (refresh)
                {
                    RefreshScripts();
                }
                return result;
            }
        }
        public bool RemoveKey(string key) => RemoveKeyInternal(key);

        public bool IsKeyRegistered(string key)
        {
            ArgumentNullException.ThrowIfNull(key, nameof(key));
            lock (_gate)
            {
                return Scripts.ContainsKey(key);
            }
        }
        public bool IsScriptRegistered(Script script)
        {
            lock (_gate)
            {
                foreach (var item in Scripts)
                {
                    if (item.Value.Contains(script))
                    {
                        return true;
                    }
                }
                return false;
            }
        }
        public bool IsScriptRegisteredWithKey(string key, Script script)
        {
            lock (_gate)
            {
                return Scripts.TryGetValue(key, out var scripts) && scripts.Contains(script);
            }
        }
        public bool IsScriptAvailableWithKey(string key, Script script)
        {
            lock (_gate)
            {
                return Scripts.TryGetValue(key, out var scripts) && scripts.Min() == script;
            }
        }

        public Dictionary<string, bool> TryRegisterMultipleScriptsInternal(IDictionary<string, Script> scripts, bool refresh = true)
        {
            ArgumentNullException.ThrowIfNull(scripts, nameof(scripts));
            if (scripts.Values.Contains(null!))
            {
                throw new ArgumentException($"encountered null in '{nameof(scripts)}.{nameof(scripts.Values)}'", nameof(scripts));
            }
            lock (_gate)
            {
                try
                {
                    var result = new Dictionary<string, bool>();
                    foreach (var item in scripts)
                    {
                        result.Add(item.Key, TryRegisterScriptInternal(item.Key, item.Value, false));
                    }
                    return result;
                }
                finally
                {
                    if (refresh)
                    {
                        RefreshScripts();
                    }
                }
            }
        }
        public Dictionary<string, bool> TryRegisterMultipleScripts(IDictionary<string, Script> scripts) => TryRegisterMultipleScriptsInternal(scripts);

        private void RegisterAliasInternal(string key, string otherKey, bool refresh = true)
        {
            ArgumentNullException.ThrowIfNull(key, nameof(key));
            ArgumentNullException.ThrowIfNull(otherKey, nameof(otherKey));
            if (!key.IsValidVariableName(this))
            {
                throw new ArgumentException("illegal variable name", nameof(key));
            }
            if (!otherKey.IsValidVariableName(this))
            {
                throw new ArgumentException("illegal variable name", nameof(otherKey));
            }
            lock (_gate)
            {
                KeyAliases.Add(key, otherKey);
                // the refresh flag used to be ignored here, which left new aliases unusable until some script changed
                if (refresh)
                {
                    RefreshScripts();
                }
            }
        }
        public void RegisterAlias(string key, string otherKey) => RegisterAliasInternal(key, otherKey);

        private Dictionary<string, List<Script>> Scripts { get; set; }
        private Dictionary<string, string> KeyAliases;

        private volatile Dictionary<string, Script> _registeredKeys;
        public ReadOnlyDictionary<string, Script> RegisteredKeys => new(_registeredKeys);
        public void RefreshScripts()
        {
            lock (_gate)
            {
                Logger.LogDebug("Refreshing registered scripts...");
                var next = new Dictionary<string, Script>();

                foreach (var item in Scripts)
                {
                    if (item.Value.Count == 0)
                    {
                        Logger.LogError($"Attempted to refresh scripts in an invalid state (a key registry was empty), aborting.");
                        _registeredKeys = new();
                        return;
                    }
                    if (item.Value.Count != 1)
                    {
                        Logger.LogWarning($"There is more than script with the name '{item.Key}', only the one with the highest priority will be available.");
                    }
                    item.Value.Sort();
                    next[item.Key] = item.Value[0];
                }

                foreach (var item in KeyAliases)
                {
                    if (next.ContainsKey(item.Key))
                    {
                        Logger.LogWarning($"The key alias '{item.Key}' was overriden and will not be available.");
                    }
                    if (!next.TryGetValue(item.Value, out var script))
                    {
                        Logger.LogError($"Failed to register key alias '{item.Key}' because the target '{item.Value}' does not exist.");
                        continue;
                    }
                    next[item.Key] = script;
                }

                _registeredKeys = next;
            }
        }
    }
}
