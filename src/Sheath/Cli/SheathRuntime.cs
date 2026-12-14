using Sheath.Core;
using Sheath.Orchestration;
using Sheath.Platform;
using Sheath.Platform.Linux;
using Sheath.Platform.Windows;

namespace Sheath.Cli;

internal sealed class SheathRuntime
{
    public SheathRuntime(
        SheathPaths? paths = null,
        CliOutput? output = null,
        IProcessRunner? processRunner = null,
        Func<HttpClient>? gitHubHttpClientFactory = null,
        Func<HttpClient>? profileHttpClientFactory = null,
        Func<string?>? tokenResolver = null,
        CoreLocator? coreLocator = null,
        Func<Stream>? rawOutputStreamFactory = null,
        IProcessPlatform? processPlatform = null,
        IRuntimeBackend? runtimeBackend = null,
        string coreId = SheathPaths.DefaultCoreId)
    {
        Paths = paths ?? new SheathPaths();
        Output = output ?? new CliOutput();
        ProcessRunner = processRunner ?? new ProcessRunner();
        GitHubHttpClientFactory = gitHubHttpClientFactory ?? GitHubReleaseClient.CreateHttpClient;
        ProfileHttpClientFactory = profileHttpClientFactory ?? ProfileFetcher.CreateHttpClient;
        TokenResolver = tokenResolver ?? (() => GitHubReleaseClient.ResolveGitHubToken());
        CoreLocator = coreLocator ?? new CoreLocator(Paths);
        RawOutputStreamFactory = rawOutputStreamFactory;
        CoreId = string.IsNullOrWhiteSpace(coreId) ? SheathPaths.DefaultCoreId : coreId;
        ProcessPlatform = processPlatform ?? (OperatingSystem.IsWindows()
            ? new WindowsProcessPlatform()
            : new LinuxProcessPlatform());
        RuntimeBackend = runtimeBackend ?? new DetachedProcessBackend(Paths, ProcessPlatform, CoreId);

        SettingsStore = new SettingsStore(Paths);
        CoreStore = new CoreStore(Paths);
        ProfileStore = new ProfileStore(Paths);
    }

    public SheathPaths Paths { get; }

    public CliOutput Output { get; }

    public IProcessRunner ProcessRunner { get; }

    public Func<HttpClient> GitHubHttpClientFactory { get; }

    public Func<HttpClient> ProfileHttpClientFactory { get; }

    public Func<string?> TokenResolver { get; }

    public CoreLocator CoreLocator { get; }

    public Func<Stream>? RawOutputStreamFactory { get; }

    public string CoreId { get; }

    public IProcessPlatform ProcessPlatform { get; }

    public IRuntimeBackend RuntimeBackend { get; }

    public SettingsStore SettingsStore { get; }

    public CoreStore CoreStore { get; }

    public ProfileStore ProfileStore { get; }

    public CoreManager CreateCoreManager() =>
        new(
            Paths,
            CoreStore,
            SettingsStore,
            new CoreInspector(ProcessRunner),
            CoreLocator,
            coreId: CoreId);

    public ConfigResolver CreateConfigResolver() => new(ProfileStore);

    public RunManager CreateRunManager() =>
        new(
            Paths,
            CreateConfigResolver(),
            CreateCoreManager(),
            ProcessPlatform,
            RuntimeBackend,
            CoreId);
}
