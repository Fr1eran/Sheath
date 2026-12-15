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
        Func<string?>? tokenResolver = null,
        CoreLocator? coreLocator = null,
        Func<Stream>? rawOutputStreamFactory = null,
        IProcessPlatform? processPlatform = null,
        IServicePlatform? servicePlatform = null)
    {
        Paths = paths ?? new SheathPaths();
        Output = output ?? new CliOutput();
        ProcessRunner = processRunner ?? new ProcessRunner();
        GitHubHttpClientFactory = gitHubHttpClientFactory ?? GitHubReleaseClient.CreateHttpClient;
        TokenResolver = tokenResolver ?? (() => GitHubReleaseClient.ResolveGitHubToken());
        CoreLocator = coreLocator ?? new CoreLocator(Paths);
        RawOutputStreamFactory = rawOutputStreamFactory;
        ProcessPlatform = processPlatform ?? (OperatingSystem.IsWindows()
            ? new WindowsProcessPlatform()
            : new LinuxProcessPlatform());
        ServicePlatform = servicePlatform ?? (OperatingSystem.IsWindows()
            ? new WindowsServicePlatform()
            : new LinuxServicePlatform(Paths, ProcessRunner, ProcessPlatform));

        SettingsStore = new SettingsStore(Paths);
        CoreStore = new CoreStore(Paths);
        ServiceManifestStore = new ServiceManifestStore(Paths);
    }

    public SheathPaths Paths { get; }

    public CliOutput Output { get; }

    public IProcessRunner ProcessRunner { get; }

    public Func<HttpClient> GitHubHttpClientFactory { get; }

    public Func<string?> TokenResolver { get; }

    public CoreLocator CoreLocator { get; }

    public Func<Stream>? RawOutputStreamFactory { get; }

    public IProcessPlatform ProcessPlatform { get; }

    public IServicePlatform ServicePlatform { get; }

    public SettingsStore SettingsStore { get; }

    public CoreStore CoreStore { get; }

    public ServiceManifestStore ServiceManifestStore { get; }

    public CoreManager CreateCoreManager() =>
        new(
            Paths,
            CoreStore,
            SettingsStore,
            new CoreInspector(ProcessRunner),
            CoreLocator,
            ServiceManifestStore);

    public RunManager CreateRunManager() =>
        new(
            Paths,
            new CoreBinaryResolver(Paths, CoreLocator),
            ProcessPlatform);

    public ServiceManager CreateServiceManager() =>
        new(
            Paths,
            ProcessPlatform,
            ServicePlatform,
            ServiceManifestStore,
            new SingBoxConfigChecker(ProcessRunner),
            CoreLocator);
}