using System.Collections.ObjectModel;

namespace PythonExpressionManager
{
    public sealed class UserScriptManager : IDisposable
    {
        public readonly string Folder;
        public readonly ScriptExecutor ScriptExecutor;
        public int DefaultPriority { get; set; }
        private readonly Dictionary<string, Script> _loadedScripts;
        private FileSystemWatcher _watcher;
        public readonly ReadOnlyDictionary<string, Script> LoadedScripts;

        private bool disposedValue;
        public UserScriptManager(string folder, ScriptExecutor executor, int defaultPriority)
        {
            ArgumentNullException.ThrowIfNull(executor, nameof(executor));
            if (!Directory.Exists(folder))
            {
                try
                {
                    Directory.CreateDirectory(folder);
                }
                catch (Exception)
                {
                    throw;
                }
            }
            Folder = folder;
            DefaultPriority = defaultPriority;
            _loadedScripts = new();
            LoadedScripts = new(_loadedScripts);
            ScriptExecutor = executor;


            _watcher = new FileSystemWatcher
            {
                Path = Folder,
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.DirectoryName,
                Filter = "*.py"
            };

            // Add event handlers
            _watcher.Changed += OnChanged;
            _watcher.Created += OnChanged;
            _watcher.Deleted += OnChanged;
            _watcher.Renamed += OnRenamed;

            foreach (var item in Directory.EnumerateFiles(Folder))
            {
                LoadScript(item);
            }
            // Start monitoring
            _watcher.EnableRaisingEvents = true;
        }
        /// <summary>
        /// Raised (on the file watcher thread) after a script was added, replaced or removed.
        /// </summary>
        public event Action? ScriptsChanged;

        private readonly object _sync = new();
        private readonly Dictionary<string, string> _sources = new();

        private static bool IsScriptFile(string path) => path.EndsWith(".py", StringComparison.OrdinalIgnoreCase);

        private string ReadSource(string filePath)
        {
            // editors often still hold the file for a moment right after saving
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    using var reader = new StreamReader(stream);
                    return reader.ReadToEnd();
                }
                catch (IOException) when (attempt < 5)
                {
                    Thread.Sleep(50);
                }
            }
        }

        private bool LoadScript(string filePath)
        {
            if (!IsScriptFile(filePath))
            {
                return false;
            }
            var scriptName = Path.GetFileNameWithoutExtension(filePath);
            if (!scriptName.IsValidVariableName(ScriptExecutor))
            {
                ScriptExecutor.Logger.LogWarning($"Ignoring script file '{Path.GetFileName(filePath)}': '{scriptName}' is not a usable tag name.");
                return false;
            }

            lock (_sync)
            {
                var replacing = _loadedScripts.TryGetValue(scriptName, out var old);
                try
                {
                    var source = ReadSource(filePath);
                    if (replacing && _sources.TryGetValue(scriptName, out var oldSource) && oldSource == source)
                    {
                        return true; // the watcher usually reports one save more than once
                    }

                    var script = new Script(ScriptExecutor.Engine, source, DefaultPriority);

                    if (replacing)
                    {
                        ScriptExecutor.RemoveScriptWithKey(scriptName, old!);
                        _loadedScripts.Remove(scriptName);
                    }
                    if (!ScriptExecutor.TryRegisterScript(scriptName, script))
                    {
                        return false;
                    }
                    _loadedScripts.Add(scriptName, script);
                    _sources[scriptName] = source;
                    ScriptExecutor.Logger.LogInfo(replacing ? $"Reloaded script '{scriptName}'." : $"Loaded script '{scriptName}'.");
                }
                catch (Exception ex)
                {
                    ScriptExecutor.Logger.LogError($"Failed to load script '{Path.GetFileName(filePath)}'"
                        + (replacing ? ", keeping the previous version" : "")
                        + $": {ex.Message}");
                    return false;
                }
            }
            ScriptsChanged?.Invoke();
            return true;
        }
        private bool RemoveScript(string path)
        {
            if (!IsScriptFile(path))
            {
                return true;
            }
            var scriptName = Path.GetFileNameWithoutExtension(path);
            lock (_sync)
            {
                if (!_loadedScripts.TryGetValue(scriptName, out var script))
                {
                    return true;
                }
                _loadedScripts.Remove(scriptName);
                _sources.Remove(scriptName);
                ScriptExecutor.RemoveScriptWithKey(scriptName, script);
                ScriptExecutor.Logger.LogInfo($"Unloaded script '{scriptName}'.");
            }
            ScriptsChanged?.Invoke();
            return true;
        }
        private void OnRenamed(object sender, RenamedEventArgs e)
        {
            RemoveScript(e.OldFullPath);
            LoadScript(e.FullPath);
        }
        private void OnChanged(object sender, FileSystemEventArgs e)
        {
            switch (e.ChangeType)
            {
                case WatcherChangeTypes.Created:
                case WatcherChangeTypes.Changed:
                    LoadScript(e.FullPath);
                    break;
                case WatcherChangeTypes.Deleted:
                    RemoveScript(e.FullPath);
                    break;
            }
        }

        private void Dispose(bool disposing)
        {
            if (!disposedValue)
            {
                if (_watcher is not null)
                {
                    _watcher.EnableRaisingEvents = false;
                    _watcher.Changed -= OnChanged;
                    _watcher.Created -= OnChanged;
                    _watcher.Deleted -= OnChanged;
                    _watcher.Renamed -= OnRenamed;
                    _watcher.Dispose();

                    _watcher = null!;
                }
                ScriptsChanged = null;
                foreach (var item in _loadedScripts)
                {
                    ScriptExecutor.RemoveScriptWithKey(item.Key, item.Value);
                    item.Value.Dispose();
                }
                _loadedScripts.Clear();

                disposedValue = true;
            }
        }
        public void Dispose()
        {
            // Do not change this code. Put cleanup code in 'Dispose(bool disposing)' method
            Dispose(disposing: true);
            GC.SuppressFinalize(this);
        }
    }
}
