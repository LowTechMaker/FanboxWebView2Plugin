using SceneGallery.PluginSdk;

namespace SceneGallery.Plugin.FanboxWebView2.Tests;

/// <summary>
/// An <see cref="IPluginContext"/> with a real storage directory, an in-memory settings store, a recorded
/// log, and recording stand-ins for user interaction and browser profiles. Nothing here starts a browser
/// or touches the network.
/// </summary>
internal sealed class FakePluginContext : IPluginContext, IDisposable
{
    private readonly CancellationTokenSource _stopping = new();

    internal FakePluginContext()
    {
        StorageDirectory = Path.Combine(Path.GetTempPath(), "FanboxTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(StorageDirectory);
    }

    public PluginManifest Manifest { get; } = new(
        "fanbox", "Fanbox", "0.0.0-test", null, null, new Version(2, 1), new Version(1, 0),
        [new BrowserProfileSlot("account", "pixiv-account", true)]);

    public string StorageDirectory { get; }

    public string Language => "en-US";

    public RecordingLog Log { get; } = new();

    IPluginLog IPluginContext.Log => Log;

    public FakeSettings Settings { get; } = new();

    IPluginSettings IPluginContext.Settings => Settings;

    public FakeUser User { get; } = new();

    IUserInteraction IPluginContext.User => User;

    public FakeProfiles Browser { get; } = new();

    IBrowserProfiles IPluginContext.Browser => Browser;

    public CancellationToken Stopping => _stopping.Token;

    public void Stop() => _stopping.Cancel();

    public List<IPluginCapability> Registered { get; } = [];

    public List<Type> RegisteredAs { get; } = [];

    public List<PluginAction> Actions { get; } = [];

    public void Register<T>(T capability) where T : class, IPluginCapability
    {
        Registered.Add(capability);
        RegisteredAs.Add(typeof(T));
    }

    public void AddAction(PluginAction action) => Actions.Add(action);

    public void Dispose()
    {
        _stopping.Dispose();
        try { Directory.Delete(StorageDirectory, recursive: true); } catch (IOException) { }
    }

    internal sealed class RecordingLog : IPluginLog
    {
        public List<string> Messages { get; } = [];

        public void Info(string message) { lock (Messages) Messages.Add(message); }

        public void Warn(string message) { lock (Messages) Messages.Add(message); }

        public void Error(string message, Exception? exception = null) { lock (Messages) Messages.Add(message); }
    }

    internal sealed class FakeUser : IUserInteraction
    {
        public List<string> Opened { get; } = [];

        public Func<string, string, string?, CancellationToken, Task<string?>>? OnRequestText { get; set; }

        public Task<string?> RequestTextAsync(string title, string message, string? placeholder, CancellationToken ct)
            => OnRequestText?.Invoke(title, message, placeholder, ct) ?? Task.FromResult<string?>(null);

        public Task OpenAsync(string pathOrUrl)
        {
            lock (Opened) Opened.Add(pathOrUrl);
            return Task.CompletedTask;
        }
    }

    /// <summary>Hands out leases over an empty temp folder; the tests never start WebView2 on it.</summary>
    internal sealed class FakeProfiles : IBrowserProfiles
    {
        public List<string> AcquiredSlots { get; } = [];

        public List<FakeLease> Leases { get; } = [];

        public Task<IBrowserProfileLease> AcquireAsync(string slot, CancellationToken ct)
        {
            var lease = new FakeLease(Path.Combine(Path.GetTempPath(), "FanboxTests", "profile-" + Guid.NewGuid().ToString("N")));
            lock (Leases)
            {
                AcquiredSlots.Add(slot);
                Leases.Add(lease);
            }
            return Task.FromResult<IBrowserProfileLease>(lease);
        }
    }

    internal sealed class FakeLease : IBrowserProfileLease
    {
        private int _disposed;

        internal FakeLease(string userDataFolder)
        {
            UserDataFolder = userDataFolder;
            Directory.CreateDirectory(userDataFolder);
        }

        public string ProfileId => "pixiv-account";

        public string UserDataFolder { get; }

        public bool IsShared => true;

        public int DisposeCount => Volatile.Read(ref _disposed);

        public ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref _disposed);
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>Follows the host's contract: legacy values are imported once, only for defined keys, and only when nothing is stored yet.</summary>
    internal sealed class FakeSettings : IPluginSettings
    {
        private readonly Dictionary<string, SettingDefinition> _definitions = [];
        private readonly Dictionary<string, string?> _values = [];

        public IReadOnlyCollection<SettingDefinition> Definitions => _definitions.Values;

        public int LegacyReads { get; private set; }

        public void Define(IReadOnlyList<SettingDefinition> definitions)
        {
            foreach (var definition in definitions)
                _definitions[definition.Key] = definition;
        }

        public void ImportLegacy(Func<IReadOnlyDictionary<string, string?>?> readLegacy)
        {
            if (_values.Count > 0) return;
            LegacyReads++;
            IReadOnlyDictionary<string, string?>? legacy;
            try { legacy = readLegacy(); }
            catch (Exception) { return; } // the host logs it and runs on defaults, as PluginSettingsStore does
            if (legacy is null) return;
            foreach (var (key, value) in legacy)
                if (_definitions.ContainsKey(key))
                    _values[key] = value;
        }

        public string? Get(string key)
            => _values.TryGetValue(key, out var value) ? value
                : _definitions.TryGetValue(key, out var definition) ? definition.DefaultValue : null;

        public void Set(string key, string? value)
        {
            _values[key] = value;
            Changed?.Invoke(key);
        }

        public event Action<string>? Changed;
    }
}
