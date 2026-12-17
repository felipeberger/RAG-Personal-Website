using System.Text.RegularExpressions;
using ApiTests.Helpers;
using Xunit;

namespace ApiTests;

/// <summary>
/// Pins the properties of the GitHub workflows that the repo's rules depend on (see "CI" and "Deployment" in
/// AGENTS.md): pinned actions, no secrets, read-only by default, and a deploy that is inert until it is switched on,
/// only runs after CI passed on main and signs in without a stored credential. It reads the YAML as text, so it adds no
/// dependency; lint the workflows themselves with actionlint (see AGENTS.md).
/// </summary>
public class DeployWorkflowTests
{
    private static string[] WorkflowPaths() =>
        Directory.GetFiles(RepoPaths.Combine(".github", "workflows"), "*.yml");

    private static string Deploy() => File.ReadAllText(RepoPaths.Combine(".github", "workflows", "deploy.yml"));

    /// <summary>Job id -> the text of the job (job ids are the two-space-indented keys under "jobs:").</summary>
    private static Dictionary<string, string> Jobs(string yaml)
    {
        var jobs = Regex.Match(yaml, @"^jobs:\s*$", RegexOptions.Multiline);
        Assert.True(jobs.Success, "no jobs: section");
        var body = yaml[(jobs.Index + jobs.Length)..];
        var heads = Regex.Matches(body, @"^  ([A-Za-z0-9_-]+):\s*$", RegexOptions.Multiline);
        var result = new Dictionary<string, string>();
        for (var i = 0; i < heads.Count; i++)
        {
            var end = i + 1 < heads.Count ? heads[i + 1].Index : body.Length;
            result[heads[i].Groups[1].Value] = body[heads[i].Index..end];
        }
        return result;
    }

    [Fact]
    public void TheWorkflowFilesAreTheOnesThisTestKnows()
    {
        Assert.Equal(["ci.yml", "deploy.yml"], WorkflowPaths().Select(Path.GetFileName).Order(StringComparer.Ordinal));
        Assert.Equal(["build-api", "build-web", "deploy", "gate"], Jobs(Deploy()).Keys.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void EveryAction_IsPinnedToACommitSha_WithTheTagInAComment()
    {
        foreach (var path in WorkflowPaths())
            foreach (var line in File.ReadAllLines(path).Where(l => l.TrimStart().StartsWith("uses:", StringComparison.Ordinal)))
                Assert.Matches(@"uses: [\w./-]+@[0-9a-f]{40} # \S+", line);
    }

    [Fact]
    public void NoWorkflow_UsesSecrets_ExceptTheBuiltInToken()
    {
        foreach (var path in WorkflowPaths())
        {
            var text = File.ReadAllText(path);
            Assert.DoesNotMatch(@"secrets\.(?!GITHUB_TOKEN)", text);
            Assert.DoesNotContain("secrets: inherit", text, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void EveryWorkflow_IsReadOnlyByDefault()
    {
        foreach (var path in WorkflowPaths())
            Assert.Matches(@"(?m)^permissions:\r?\n  contents: read\r?\n(?!  )", File.ReadAllText(path));
    }

    [Fact]
    public void OnlyTheDeployJob_CanRequestAnOidcToken()
    {
        foreach (var path in WorkflowPaths().Where(p => Path.GetFileName(p) != "deploy.yml"))
            Assert.DoesNotContain("id-token", File.ReadAllText(path), StringComparison.Ordinal);

        foreach (var (id, text) in Jobs(Deploy()))
            Assert.Equal(id == "deploy", text.Contains("id-token: write", StringComparison.Ordinal));
    }

    [Fact]
    public void Deploy_IsInertUnlessEnabled_AndEveryOtherJobDependsOnTheGate()
    {
        var jobs = Jobs(Deploy());

        Assert.Contains("vars.DEPLOY_ENABLED == 'true'", jobs["gate"], StringComparison.Ordinal);
        foreach (var (id, text) in jobs.Where(j => j.Key != "gate"))
            Assert.True(Regex.IsMatch(text, @"(?m)^    needs: (gate|\[gate,)"), $"job '{id}' must need the gate");
    }

    [Fact]
    public void Deploy_OnlyRunsAfterCiOnMain_OrManually()
    {
        var yaml = Deploy();

        Assert.DoesNotContain("pull_request", yaml, StringComparison.Ordinal); // also rules out pull_request_target
        Assert.Matches(@"workflow_run:\r?\n    workflows: \[CI\]\r?\n    types: \[completed\]\r?\n    branches: \[main\]", yaml);
        Assert.Contains("github.event.workflow_run.conclusion == 'success'", yaml, StringComparison.Ordinal);
        Assert.Contains("github.event.workflow_run.event == 'push'", yaml, StringComparison.Ordinal);
        Assert.Contains("github.event.workflow_run.head_branch == 'main'", yaml, StringComparison.Ordinal);
        Assert.Contains("workflow_dispatch:", yaml, StringComparison.Ordinal);
    }

    [Fact]
    public void Deploy_WatchesTheWorkflowCalledCi()
    {
        // workflow_run matches by the workflow's name: renaming ci.yml's "name: CI" would silently stop all deploys.
        Assert.Matches(@"(?m)^name: CI\r?$", File.ReadAllText(RepoPaths.Combine(".github", "workflows", "ci.yml")));
    }

    [Fact]
    public void Deploy_ChecksThatCiPassedForTheCommit_AndThatItIsNotStale()
    {
        var gate = Jobs(Deploy())["gate"];

        Assert.Contains("actions/workflows/ci.yml/runs", gate, StringComparison.Ordinal);
        Assert.Contains("no longer the tip of main", gate, StringComparison.Ordinal);
        Assert.Contains("is not an ancestor of main", gate, StringComparison.Ordinal);
    }

    [Fact]
    public void Deploy_UsesTheProductionEnvironment_AndNeverCancelsADeploy()
    {
        var deploy = Jobs(Deploy())["deploy"];

        Assert.Contains("name: production", deploy, StringComparison.Ordinal);
        Assert.Contains("group: deploy-production", deploy, StringComparison.Ordinal);
        Assert.Contains("cancel-in-progress: false", deploy, StringComparison.Ordinal);
    }

    [Fact]
    public void Deploy_TakesTheAzureIdsFromVariables_NotFromSecrets()
    {
        var yaml = Deploy();

        foreach (var line in new[]
                 {
                     "client-id: ${{ vars.AZURE_CLIENT_ID }}",
                     "tenant-id: ${{ vars.AZURE_TENANT_ID }}",
                     "subscription-id: ${{ vars.AZURE_SUBSCRIPTION_ID }}",
                 })
            Assert.Contains(line, yaml, StringComparison.Ordinal);
    }

    [Fact]
    public void Deploy_NeverPutsUntrustedInputIntoShellText()
    {
        // inputs.* and github.event.* may only appear as "KEY: ${{ ... }}" (env or with), never inside a run script,
        // where a crafted value could inject commands.
        var lines = Deploy().Split('\n')
            .Where(l => l.Contains("${{", StringComparison.Ordinal)
                        && (l.Contains("inputs.", StringComparison.Ordinal) || l.Contains("github.event.", StringComparison.Ordinal)));

        foreach (var line in lines)
            Assert.Matches(@"^\s*[A-Za-z_-]+: \$\{\{ [^}]+ \}\}\s*$", line);
    }

    [Fact]
    public void ManualRun_DeploysTheCommitItWasStartedFrom_NotOneTypedIntoAForm()
    {
        // A manual run that builds and runs a revision named in an input is what CodeQL flags
        // (actions/cache-poisoning/poisonable-step). The only input is the optional chat probe.
        var yaml = Deploy();

        Assert.DoesNotContain("inputs.ref", yaml, StringComparison.Ordinal);
        Assert.DoesNotContain("INPUT_REF", yaml, StringComparison.Ordinal);
        Assert.Contains("DISPATCH_SHA: ${{ github.sha }}", yaml, StringComparison.Ordinal);
        var inputs = Regex.Match(yaml, @"(?m)^    inputs:\r?\n((?:      .*\r?\n|\r?\n)+)").Groups[1].Value;
        Assert.Equal(["chat_probe"], Regex.Matches(inputs, @"(?m)^      ([a-z_]+):\s*$").Select(m => m.Groups[1].Value));
    }

    [Fact]
    public void Deploy_NeverWritesToGithubEnvOrPath()
    {
        // Values read from the checked-out commit (a manual run may pick any commit on main) must not be able to
        // define environment variables or extend PATH for later steps (CodeQL: actions/envvar-injection).
        Assert.DoesNotMatch(@">>\s*""?\$GITHUB_(ENV|PATH)", Deploy());
        Assert.Contains("CHUNKS: ${{ steps.package.outputs.chunks }}", Deploy(), StringComparison.Ordinal);
        Assert.Contains("[[ $chunks =~ ^[0-9]+$ ]]", Deploy(), StringComparison.Ordinal);
    }

    [Fact]
    public void Deploy_UsesNoSharedCache()
    {
        // The jobs build a commit chosen by a manual run: a build that can write to a cache the default branch also
        // reads is a cache-poisoning route (CodeQL: actions/cache-poisoning). Comments may mention the word.
        Assert.DoesNotMatch(@"(?m)^\s*(cache|cache-dependency-path|path-cache):", Deploy());
        Assert.DoesNotContain("actions/cache", Deploy(), StringComparison.Ordinal);
        // setup-node caches by itself when package.json names a package manager; the deploy build must say no.
        Assert.Contains("package-manager-cache: false", Jobs(Deploy())["build-web"], StringComparison.Ordinal);
    }

    [Fact]
    public void Deploy_BuildsExactlyTheCommitTheGateApproved_WithoutAnInputControlledCheckoutRef()
    {
        // The checkout takes no `ref` (CodeQL treats a ref coming from a job output as untrusted in a manually
        // dispatched workflow), so every job proves it got the approved commit instead.
        Assert.DoesNotMatch(@"(?m)^\s+ref:", Deploy());
        foreach (var (id, text) in Jobs(Deploy()).Where(j => j.Key != "gate"))
        {
            Assert.Contains("persist-credentials: false", text, StringComparison.Ordinal);
            Assert.Contains("APPROVED_SHA: ${{ needs.gate.outputs.sha }}", text, StringComparison.Ordinal);
            Assert.Contains("""[ "$(git rev-parse HEAD)" != "$APPROVED_SHA" ]""", text, StringComparison.Ordinal);
            Assert.True(id is "build-api" or "build-web" or "deploy");
        }
    }

    [Fact]
    public void EveryJob_RunsOnUbuntu2404_AndHasATimeout()
    {
        foreach (var path in WorkflowPaths())
            foreach (var (id, text) in Jobs(File.ReadAllText(path)))
            {
                Assert.Contains("runs-on: ubuntu-24.04", text, StringComparison.Ordinal);
                var minutes = int.Parse(Regex.Match(text, @"timeout-minutes: (\d+)").Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
                // The deploy job is the one exception to 10 minutes: two deployments plus smoke checks that retry.
                Assert.True(minutes <= (id == "deploy" ? 15 : 10), $"{id}: timeout-minutes {minutes}");
            }
    }

    [Fact]
    public void Deploy_RunsTheSmokeScript_ThatExists()
    {
        Assert.True(File.Exists(SmokeScript.FilePath));
        Assert.Contains("scripts/smoke-check.sh", Jobs(Deploy())["deploy"], StringComparison.Ordinal);
    }

    [Fact]
    public void Deploy_BuildsTheWebAppWithBothBuildTimeAddresses()
    {
        var web = Jobs(Deploy())["build-web"];

        Assert.Contains("VITE_API_URL: ${{ vars.API_URL }}", web, StringComparison.Ordinal);
        Assert.Contains("VITE_SITE_URL: ${{ vars.SITE_URL }}", web, StringComparison.Ordinal);
    }
}
