using Sheath.Core;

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
        Func<Stream>? rawOutputStreamFactory = null)
    {
        Paths = paths ?? new SheathPaths();
        Output = output ?? new CliOutput();
        ProcessRunner = processRunner ?? new ProcessRunner();
        GitHubHttpClientFactory = gitHubHttpClientFactory ?? GitHubReleaseClient.CreateHttpClient;
        ProfileHttpClientFactory = profileHttpClientFactory ?? ProfileFetcher.CreateHttpClient;
        TokenResolver = tokenResolver ?? (() => GitHubReleaseClient.ResolveGitHubToken());
        CoreLocator = coreLocator ?? new CoreLocator(Paths);
        RawOutputStreamFactory = rawOutputStreamFactory;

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

    public SettingsStore SettingsStore { get; }

    public CoreStore CoreStore { get; }

    public ProfileStore ProfileStore { get; }
}
