using System.Diagnostics;
using System.Text;
using EngineeringPlatform.Api.Application;

namespace EngineeringPlatform.Api.Infrastructure;

public sealed class LocalDotnetVerificationExecutor(IConfiguration configuration, ILogger<LocalDotnetVerificationExecutor> logger) : ILocalVerificationExecutor
{
    public async Task<LocalVerificationResult> VerifyAsync(string repository, string branch, CancellationToken cancellationToken)
    {
        var token = configuration["Secrets:GitHubToken"];
        if (string.IsNullOrWhiteSpace(token))
            return new LocalVerificationResult(false, "", "", "Missing Secrets:GitHubToken for isolated repository checkout.");

        var tempRoot = Path.Combine(Path.GetTempPath(), "engineering-platform", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            var apiUrl = configuration["Engineering:GitHub:ApiUrl"] ?? "https://api.github.com/";
            var cloneBase = BuildCloneBase(apiUrl);
            var cloneUrl = $"{cloneBase.TrimEnd('/')}/{repository}.git";
            var clone = await RunAsync("git", $"clone --single-branch --branch {Quote(branch)} --depth 1 {Quote(cloneUrl)} {Quote(tempRoot)}", tempRoot,
                ConfigureGitAuth(token), cancellationToken);
            if (!clone.Passed)
                return new LocalVerificationResult(false, clone.Output, "", "Repository clone failed. " + clone.Error);

            var target = FindBuildTarget(tempRoot);
            if (target is null)
                return new LocalVerificationResult(false, "", "", "No .sln, .slnx or .csproj file was found in the isolated checkout.");

            var build = await RunAsync("dotnet", $"build {Quote(target)} --nologo", tempRoot,
                new Dictionary<string, string>
                {
                    ["ASPNETCORE_ENVIRONMENT"] = "Testing",
                    ["DOTNET_ENVIRONMENT"] = "Testing"
                }, cancellationToken);
            if (!build.Passed)
                return new LocalVerificationResult(false, build.Output, "", "dotnet build failed. " + build.Error);

            var test = await RunAsync("dotnet", $"test {Quote(target)} --no-build --nologo", tempRoot,
                new Dictionary<string, string>
                {
                    ["ASPNETCORE_ENVIRONMENT"] = "Testing",
                    ["DOTNET_ENVIRONMENT"] = "Testing"
                }, cancellationToken);
            return test.Passed
                ? new LocalVerificationResult(true, build.Output, test.Output, null)
                : new LocalVerificationResult(false, build.Output, test.Output, "dotnet test failed. " + test.Error);
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch (Exception exception) { logger.LogWarning(exception, "Could not delete isolated verification directory {Directory}", tempRoot); }
        }
    }

    private static string BuildCloneBase(string apiUrl)
    {
        if (Uri.TryCreate(apiUrl, UriKind.Absolute, out var uri) && uri.Host.Equals("api.github.com", StringComparison.OrdinalIgnoreCase))
            return "https://github.com";
        if (Uri.TryCreate(apiUrl, UriKind.Absolute, out uri))
            return $"{uri.Scheme}://{uri.Authority}";
        throw new InvalidOperationException("Engineering:GitHub:ApiUrl must be an absolute HTTPS URL.");
    }

    private static Dictionary<string, string> ConfigureGitAuth(string token)
    {
        var encoded = Convert.ToBase64String(Encoding.ASCII.GetBytes($"x-access-token:{token}"));
        return new Dictionary<string, string>
        {
            ["GIT_CONFIG_COUNT"] = "1",
            ["GIT_CONFIG_KEY_0"] = "http.extraheader",
            ["GIT_CONFIG_VALUE_0"] = $"AUTHORIZATION: basic {encoded}"
        };
    }

    private static string? FindBuildTarget(string root)
    {
        var solution = Directory.EnumerateFiles(root, "*.slnx", SearchOption.AllDirectories).FirstOrDefault()
            ?? Directory.EnumerateFiles(root, "*.sln", SearchOption.AllDirectories).FirstOrDefault();
        if (solution is not null) return solution;
        return Directory.EnumerateFiles(root, "*.csproj", SearchOption.AllDirectories).FirstOrDefault();
    }

    private static string Quote(string value)
        => "\"" + value.Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";

    private static async Task<ProcessResult> RunAsync(string fileName, string arguments, string workingDirectory,
        IReadOnlyDictionary<string, string> environment, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(20));
        var startInfo = new ProcessStartInfo(fileName, arguments)
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var pair in environment) startInfo.Environment[pair.Key] = pair.Value;

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException($"Could not start {fileName}.");
        var stdoutTask = process.StandardOutput.ReadToEndAsync(timeout.Token);
        var stderrTask = process.StandardError.ReadToEndAsync(timeout.Token);
        await process.WaitForExitAsync(timeout.Token);
        var stdout = await stdoutTask;
        var stderr = await stderrTask;
        if (timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            return new ProcessResult(false, stdout, "The verification process timed out after 20 minutes.");
        return new ProcessResult(process.ExitCode == 0, stdout, stderr);
    }

    private sealed record ProcessResult(bool Passed, string Output, string Error);
}
