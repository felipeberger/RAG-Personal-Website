using System.Diagnostics;
using System.Text.RegularExpressions;
using ApiTests.Helpers;
using Xunit;

namespace ApiTests;

/// <summary>
/// scripts/provision-azure.sh, the owner's one-off setup of the API's Azure resources and the deploy identity.
/// It is driven as a child process with a stub <c>az</c> first on the PATH that records every call, so these tests
/// never touch Azure: they pin that --dry-run changes nothing, that a real run makes the intended changes and no
/// client secret, and that it stops before any change when the Static Web App is not set up as agreed.
/// </summary>
public partial class ProvisionScriptTests
{
    private const string UnlinkedWithToken = "DeploymentToken\nnone";

    private static string ScriptPath => RepoPaths.Combine("scripts", "provision-azure.sh");

    // A change is any az command that creates, sets, assigns, updates or deletes something.
    [GeneratedRegex(@"\b(create|set|assign|update|delete|register)\b")]
    private static partial Regex ChangeCommand();

    private static Task<(ScriptResult Result, string[] Calls)> RunAsync(string swaState, params string[] args) =>
        RunWithProvidersAsync(swaState, "Registered", args);

    private static Task<(ScriptResult Result, string[] Calls)> RunWithProvidersAsync(string swaState, string providerState, string[] args) =>
        RunWithEnvironmentAsync(swaState, providerState, new Dictionary<string, string>(), args);

    /// <param name="extraEnvironment">Switches for the stub az (for example how many role assignments fail first).</param>
    private static async Task<(ScriptResult Result, string[] Calls)> RunWithEnvironmentAsync(string swaState, string providerState, Dictionary<string, string> extraEnvironment, string[] args)
    {
        var dir = Directory.CreateTempSubdirectory("provision-test-").FullName;
        try
        {
            var log = Path.Combine(dir, "calls.log");
            var az = Path.Combine(dir, "az");
            await File.WriteAllTextAsync(az, StubAz);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(az, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

            var start = new ProcessStartInfo("bash") { RedirectStandardOutput = true, RedirectStandardError = true };
            start.ArgumentList.Add(ScriptPath);
            foreach (var argument in args) start.ArgumentList.Add(argument);
            start.Environment["PATH"] = dir + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH");
            start.Environment["AZ_LOG"] = log;
            start.Environment["SWA_STATE"] = swaState;
            start.Environment["PROVIDER_STATE"] = providerState;
            start.Environment["ROLE_RETRY_DELAY"] = "0";
            start.Environment["ROLE_FAILURES_DIR"] = dir;
            foreach (var (key, value) in extraEnvironment) start.Environment[key] = value;

            using var process = Process.Start(start)!;
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            await process.WaitForExitAsync(timeout.Token);
            var calls = File.Exists(log) ? await File.ReadAllLinesAsync(log) : [];
            return (new ScriptResult(process.ExitCode, await output, await error), calls);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private static string[] Changes(string[] calls) => [.. calls.Where(c => ChangeCommand().IsMatch(c))];

    // ---------- Arguments (no az needed: these fail before it is looked for) ----------

    [RequiresBashAndCurlFact]
    public async Task Script_HasValidBashSyntax()
    {
        var result = await SmokeScript.RunBashAsync("-n", ScriptPath);

        Assert.True(result.ExitCode == 0, result.All);
    }

    [RequiresBashAndCurlFact]
    public async Task Help_ListsTheOptionsAndExitsZero()
    {
        var (result, calls) = await RunAsync(UnlinkedWithToken, "--help");

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("--app", result.Output, StringComparison.Ordinal);
        Assert.Contains("--dry-run", result.Output, StringComparison.Ordinal);
        Assert.Empty(calls);
    }

    [RequiresBashAndCurlFact]
    public async Task MissingApp_IsAUsageError()
    {
        var (result, calls) = await RunAsync(UnlinkedWithToken, "--dry-run");

        Assert.Equal(2, result.ExitCode);
        Assert.Contains("--app is required", result.Error, StringComparison.Ordinal);
        Assert.Empty(calls);
    }

    [RequiresBashAndCurlTheory]
    [InlineData("Upper")]
    [InlineData("under_score")]
    [InlineData("-leading")]
    [InlineData("trailing-")]
    [InlineData("has space")]
    public async Task InvalidAppName_IsAUsageError(string name)
    {
        var (result, calls) = await RunAsync(UnlinkedWithToken, "--app", name);

        Assert.Equal(2, result.ExitCode);
        Assert.Contains("--app must be", result.Error, StringComparison.Ordinal);
        Assert.Empty(calls);
    }

    [RequiresBashAndCurlFact]
    public async Task UnknownArgument_IsAUsageError()
    {
        var (result, calls) = await RunAsync(UnlinkedWithToken, "--app", "my-api", "--force");

        Assert.Equal(2, result.ExitCode);
        Assert.Contains("unknown argument '--force'", result.Error, StringComparison.Ordinal);
        Assert.Empty(calls);
    }

    // ---------- Behaviour against the stub ----------

    [RequiresBashAndCurlFact]
    public async Task DryRun_PrintsEveryChangeAndMakesNone()
    {
        var (result, calls) = await RunAsync(UnlinkedWithToken, "--app", "my-api", "--dry-run");

        Assert.True(result.ExitCode == 0, result.All);
        Assert.Empty(Changes(calls));
        Assert.Contains("+ az webapp create", result.Output, StringComparison.Ordinal);
        Assert.Contains("+ az role definition create", result.Output, StringComparison.Ordinal);
        Assert.Contains("+ az ad app federated-credential create", result.Output, StringComparison.Ordinal);
    }

    [RequiresBashAndCurlFact]
    public async Task RoleAssignmentThatIsNotVisibleYet_IsRetriedUntilItWorks()
    {
        var (result, calls) = await RunWithEnvironmentAsync(UnlinkedWithToken, "Registered", new() { ["ROLE_NOT_VISIBLE_TIMES"] = "3" }, ["--app", "my-api"]);

        Assert.True(result.ExitCode == 0, result.All);
        Assert.Contains("not visible yet", result.Output, StringComparison.Ordinal);
        // The first assignment failed three times, then worked; the other two were made once each.
        Assert.Equal(3 + 3, calls.Count(c => c.StartsWith("role assignment create", StringComparison.Ordinal)));
    }

    [RequiresBashAndCurlFact]
    public async Task RoleAssignmentThatNeverWorks_StopsWithAnError()
    {
        var (result, calls) = await RunWithEnvironmentAsync(UnlinkedWithToken, "Registered", new() { ["ROLE_NOT_VISIBLE_TIMES"] = "100" }, ["--app", "my-api"]);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("could not assign Cognitive Services OpenAI User after 8 attempts", result.Error, StringComparison.Ordinal);
        Assert.Equal(8, calls.Count(c => c.StartsWith("role assignment create", StringComparison.Ordinal)));
    }

    [RequiresBashAndCurlFact]
    public async Task Run_RegistersEveryProviderThatIsNotRegistered_BeforeUsingIt()
    {
        var (result, calls) = await RunWithProvidersAsync(UnlinkedWithToken, "NotRegistered", ["--app", "my-api"]);

        Assert.True(result.ExitCode == 0, result.All);
        foreach (var provider in new[] { "Microsoft.Web", "Microsoft.OperationalInsights", "Microsoft.Insights", "Microsoft.CognitiveServices", "Microsoft.Authorization" })
            Assert.Contains($"provider register --namespace {provider} --wait", calls);

        // Registering comes before the first resource is created (the console-log setting needs Microsoft.Insights).
        var firstRegister = Array.FindIndex(calls, c => c.StartsWith("provider register", StringComparison.Ordinal));
        var firstCreate = Array.FindIndex(calls, c => c.Contains(" create ", StringComparison.Ordinal) && !c.StartsWith("provider", StringComparison.Ordinal));
        Assert.InRange(firstRegister, 0, firstCreate - 1);
    }

    [RequiresBashAndCurlFact]
    public async Task Run_LeavesRegisteredProvidersAlone()
    {
        var (result, calls) = await RunAsync(UnlinkedWithToken, "--app", "my-api");

        Assert.True(result.ExitCode == 0, result.All);
        Assert.DoesNotContain(calls, c => c.StartsWith("provider register", StringComparison.Ordinal));
    }

    [RequiresBashAndCurlFact]
    public async Task DryRun_PrintsProviderRegistrationButDoesNotDoIt()
    {
        var (result, calls) = await RunWithProvidersAsync(UnlinkedWithToken, "NotRegistered", ["--app", "my-api", "--dry-run"]);

        Assert.True(result.ExitCode == 0, result.All);
        Assert.Contains("+ az provider register --namespace Microsoft.Insights --wait", result.Output, StringComparison.Ordinal);
        Assert.Empty(Changes(calls));
    }

    [RequiresBashAndCurlFact]
    public async Task Run_MakesTheAgreedChanges()
    {
        var (result, calls) = await RunAsync(UnlinkedWithToken, "--app", "my-api");

        Assert.True(result.ExitCode == 0, result.All);
        var changes = Changes(calls);

        // The API: workspace, plan, web app (HTTPS only), hardening, identity, settings, console logs.
        Assert.Contains(changes, c => c.StartsWith("monitor log-analytics workspace create", StringComparison.Ordinal) && c.Contains("--retention-time 30", StringComparison.Ordinal));
        Assert.Contains(changes, c => c.StartsWith("appservice plan create", StringComparison.Ordinal) && c.Contains("--sku B1", StringComparison.Ordinal) && c.Contains("--number-of-workers 1", StringComparison.Ordinal));
        Assert.Contains(changes, c => c.StartsWith("webapp create", StringComparison.Ordinal) && c.Contains("--https-only true", StringComparison.Ordinal) && c.Contains("DOTNETCORE:10.0", StringComparison.Ordinal));
        Assert.Contains(changes, c => c.StartsWith("webapp config set", StringComparison.Ordinal) && c.Contains("--always-on true", StringComparison.Ordinal) && c.Contains("--min-tls-version 1.2", StringComparison.Ordinal) && c.Contains("--ftps-state Disabled", StringComparison.Ordinal));
        Assert.Contains(changes, c => c.StartsWith("webapp identity assign", StringComparison.Ordinal));
        Assert.Contains(changes, c => c.StartsWith("monitor diagnostic-settings create", StringComparison.Ordinal) && c.Contains("AppServiceConsoleLogs", StringComparison.Ordinal));

        // The settings the API needs, with the default host as the only allowed host and no logging of questions.
        var settings = Assert.Single(changes, c => c.StartsWith("webapp config appsettings set", StringComparison.Ordinal));
        Assert.Contains("AzureOpenAI__Endpoint=https://oai.example/", settings, StringComparison.Ordinal);
        Assert.Contains("AzureOpenAI__AllowedOrigins__0=https://felipeberger.dev", settings, StringComparison.Ordinal);
        Assert.Contains("Hosting__TrustForwardedHeaders=true", settings, StringComparison.Ordinal);
        Assert.Contains("AllowedHosts=my-api.azurewebsites.net", settings, StringComparison.Ordinal);
        Assert.DoesNotContain("LogQuestionText", settings, StringComparison.Ordinal);
        Assert.DoesNotContain("ASPNETCORE_ENVIRONMENT", settings, StringComparison.Ordinal);

        // OIDC identity: federated credential for the production environment only.
        var credential = Assert.Single(changes, c => c.StartsWith("ad app federated-credential create", StringComparison.Ordinal));
        Assert.Contains(ImmutableSubject, credential, StringComparison.Ordinal);
        Assert.Contains("api://AzureADTokenExchange", credential, StringComparison.Ordinal);
    }

    // ---------- The federated credential's subject (what GitHub puts in the token) ----------

    private const string ImmutableSubject = "repo:felipeberger@3889386/RAG-Personal-Website@1454895545:environment:production";
    private const string NameSubject = "repo:felipeberger/RAG-Personal-Website:environment:production";

    [RequiresBashAndCurlFact]
    public async Task Credential_UsesTheNumericIdsGitHubPutsInTheToken()
    {
        var (result, calls) = await RunAsync(UnlinkedWithToken, "--app", "my-api");

        Assert.True(result.ExitCode == 0, result.All);
        Assert.Contains($"\"subject\":\"{ImmutableSubject}\"", Assert.Single(calls, c => c.StartsWith("ad app federated-credential create", StringComparison.Ordinal)), StringComparison.Ordinal);
        Assert.DoesNotContain(calls, c => c.Contains(NameSubject, StringComparison.Ordinal));
    }

    [RequiresBashAndCurlFact]
    public async Task ExistingCredentialWithTheOldNameSubject_IsUpdatedNotDuplicated()
    {
        var (result, calls) = await RunWithEnvironmentAsync(UnlinkedWithToken, "Registered", new() { ["CREDENTIAL_SUBJECT"] = NameSubject }, ["--app", "my-api"]);

        Assert.True(result.ExitCode == 0, result.All);
        var update = Assert.Single(calls, c => c.StartsWith("ad app federated-credential update", StringComparison.Ordinal));
        Assert.Contains(ImmutableSubject, update, StringComparison.Ordinal);
        Assert.Contains("--federated-credential-id github-production", update, StringComparison.Ordinal);
        Assert.DoesNotContain(calls, c => c.StartsWith("ad app federated-credential create", StringComparison.Ordinal));
    }

    [RequiresBashAndCurlFact]
    public async Task ExistingCredentialWithTheRightSubject_IsLeftAlone()
    {
        var (result, calls) = await RunWithEnvironmentAsync(UnlinkedWithToken, "Registered", new() { ["CREDENTIAL_SUBJECT"] = ImmutableSubject }, ["--app", "my-api"]);

        Assert.True(result.ExitCode == 0, result.All);
        Assert.DoesNotContain(calls, c => c.StartsWith("ad app federated-credential create", StringComparison.Ordinal) || c.StartsWith("ad app federated-credential update", StringComparison.Ordinal));
    }

    [RequiresBashAndCurlFact]
    public async Task OidcSubjectOverride_IsUsedWithoutAskingGitHub()
    {
        var (result, calls) = await RunWithEnvironmentAsync(UnlinkedWithToken, "Registered", new() { ["OIDC_SUBJECT"] = NameSubject }, ["--app", "my-api"]);

        Assert.True(result.ExitCode == 0, result.All);
        Assert.Contains(NameSubject, Assert.Single(calls, c => c.StartsWith("ad app federated-credential create", StringComparison.Ordinal)), StringComparison.Ordinal);
        Assert.DoesNotContain(calls, c => c.Contains("api.github.com", StringComparison.Ordinal));
    }

    [RequiresBashAndCurlFact]
    public async Task GitHubUnreadable_StopsBeforeAnyChange()
    {
        var (result, calls) = await RunWithEnvironmentAsync(UnlinkedWithToken, "Registered", new() { ["GITHUB_FAIL"] = "1" }, ["--app", "my-api"]);

        Assert.Equal(2, result.ExitCode);
        Assert.Contains("set OIDC_SUBJECT yourself", result.Error, StringComparison.Ordinal);
        Assert.Empty(Changes(calls));
    }

    [RequiresBashAndCurlFact]
    public async Task Run_GrantsOnlyTheNarrowRolesAndNoClientSecret()
    {
        var (result, calls) = await RunAsync(UnlinkedWithToken, "--app", "my-api");

        Assert.True(result.ExitCode == 0, result.All);
        var assignments = Changes(calls).Where(c => c.StartsWith("role assignment create", StringComparison.Ordinal)).ToArray();

        Assert.Equal(3, assignments.Length);
        Assert.Contains(assignments, a => a.Contains("--role Cognitive Services OpenAI User", StringComparison.Ordinal) && a.Contains("/accounts/fberger-personal-oai", StringComparison.Ordinal));
        Assert.Contains(assignments, a => a.Contains("--role Website Contributor", StringComparison.Ordinal) && a.Contains("/sites/my-api", StringComparison.Ordinal));
        Assert.Contains(assignments, a => a.Contains("Static Web App token reader", StringComparison.Ordinal) && a.Contains("/staticSites/felipe-berger-website", StringComparison.Ordinal));

        // Nothing at subscription or resource-group scope, and no secret or password for the deploy identity.
        Assert.DoesNotContain(assignments, a => a.EndsWith("--scope /subscriptions/sub-1", StringComparison.Ordinal));
        Assert.DoesNotContain(assignments, a => a.EndsWith("/resourceGroups/rg-personal-site", StringComparison.Ordinal));
        Assert.DoesNotContain(calls, c => c.Contains("password", StringComparison.OrdinalIgnoreCase) || c.Contains("credential reset", StringComparison.Ordinal) || c.Contains("ad app credential", StringComparison.Ordinal) || c.Contains("--years", StringComparison.Ordinal));

        // The custom role can only read the Static Web App and list its token, and only on that app.
        var role = Assert.Single(Changes(calls), c => c.StartsWith("role definition create", StringComparison.Ordinal));
        Assert.Contains("Microsoft.Web/staticSites/listSecrets/action", role, StringComparison.Ordinal);
        Assert.Contains("\"AssignableScopes\":[\"/subscriptions/sub-1/resourceGroups/rg-personal-site/providers/Microsoft.Web/staticSites/felipe-berger-website\"]", role, StringComparison.Ordinal);
    }

    [RequiresBashAndCurlTheory]
    [InlineData("GitHub\nnone")]
    [InlineData("GitHub\nhttps://github.com/felipeberger/RAG-Personal-Website")]
    [InlineData("\nnone")]
    public async Task StaticWebAppNotOnTheTokenPolicy_StopsBeforeAnyChange(string swaState)
    {
        var (result, calls) = await RunAsync(swaState, "--app", "my-api");

        Assert.Equal(2, result.ExitCode);
        Assert.Contains("must use the deployment-token policy", result.Error, StringComparison.Ordinal);
        Assert.Empty(Changes(calls));
    }

    // The deploy action fills in the repository on the first deployment (provider GitHub, branch main) and the policy
    // stays on the token, so a Static Web App that has already been deployed to must still be accepted.
    [RequiresBashAndCurlFact]
    public async Task StaticWebAppFilledInByTheFirstDeploy_IsStillAccepted()
    {
        var (result, _) = await RunAsync("DeploymentToken\nhttps://github.com/felipeberger/RAG-Personal-Website", "--app", "my-api", "--dry-run");

        Assert.True(result.ExitCode == 0, result.All);
        Assert.Contains("uses the deployment token", result.Output, StringComparison.Ordinal);
    }

    // A stand-in for the Azure CLI: logs every call and answers the reads the script makes. Resources do not
    // exist yet (every `show` fails, every `list` is empty) except what the preconditions need; an app registration
    // and a service principal appear once they were created.
    private const string StubAz = """
        #!/usr/bin/env bash
        echo "$*" >> "$AZ_LOG"
        args="$*"
        case "$args" in
          "account show --query id -o tsv") echo sub-1 ;;
          "account show --query tenantId -o tsv") echo tenant-1 ;;
          "group show"*) ;;
          "cognitiveservices account show"*"--query id"*) echo /subscriptions/sub-1/resourceGroups/rg-personal-site/providers/Microsoft.CognitiveServices/accounts/fberger-personal-oai ;;
          "cognitiveservices account show"*"properties.endpoint"*) echo https://oai.example/ ;;
          "rest "*"api.github.com"*)
            [ -z "${GITHUB_FAIL:-}" ] || exit 1
            printf '%s\n' felipeberger 3889386 RAG-Personal-Website 1454895545
            ;;
          "ad app federated-credential list"*) echo "${CREDENTIAL_SUBJECT:-}" ;;
          "rest "*) printf '%s\n' "$SWA_STATE" ;;
          "provider show"*) echo "$PROVIDER_STATE" ;;
          "role assignment create"*)
            # ROLE_NOT_VISIBLE_TIMES=n makes the first n role assignments fail, like a role created a moment ago.
            done_count=$(cat "$ROLE_FAILURES_DIR/failed" 2>/dev/null || echo 0)
            if [ "$done_count" -lt "${ROLE_NOT_VISIBLE_TIMES:-0}" ]; then
              echo $((done_count + 1)) > "$ROLE_FAILURES_DIR/failed"
              echo "(RoleDefinitionDoesNotExist) Role does not exist" >&2
              exit 1
            fi
            ;;
          *"identity show"*) echo principal-1 ;;
          "ad app list"*) if grep -q "^ad app create" "$AZ_LOG"; then echo app-1; fi ;;
          "ad sp list"*) if grep -q "^ad sp create" "$AZ_LOG"; then echo sp-1; fi ;;
          *" show "* | *" show") exit 1 ;;
          *) ;;
        esac
        exit 0
        """;
}
