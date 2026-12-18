#!/usr/bin/env bash
# Creates the Azure resources the API needs, and the identity the deploy workflow signs in with (owner checklist
# items 1, 2 and 4 in AGENTS.md, "Deploy workflow"). Run it yourself, signed in with `az login`, as an Owner of the
# subscription. Nothing in CI calls it.
#
#   scripts/provision-azure.sh --app my-unique-api-name --dry-run   # reads Azure, prints every change, makes none
#   scripts/provision-azure.sh --app my-unique-api-name             # makes the changes
#
# Safe to run again: a resource that already exists is left alone. It does NOT create or touch the Static Web App
# (made by hand, see the checklist), the OpenAI resource, the budget, DNS, the GitHub environment or its variables
# (it prints the variables at the end), and it never sets DEPLOY_ENABLED.
set -euo pipefail

usage() {
  cat <<'EOF'
Usage: provision-azure.sh --app NAME [--dry-run]

  --app NAME   App Service name; becomes NAME.azurewebsites.net, so it must be globally unique
               (lowercase letters, digits and hyphens)
  --dry-run    read from Azure and print every change instead of making it
  -h, --help   show this help

Names can be overridden with environment variables: RG, LOCATION, PLAN, WORKSPACE, SWA, OPENAI, SITE_URL,
GH_REPO, DEPLOY_APP, OIDC_SUBJECT (the federated credential's subject; default: read from the GitHub API),
ROLE_RETRY_DELAY (seconds between role-assignment retries, default 15).
EOF
}

RG=${RG:-rg-personal-site}
LOCATION=${LOCATION:-australiaeast}
PLAN=${PLAN:-plan-personal-site}
WORKSPACE=${WORKSPACE:-log-personal-site}
SWA=${SWA:-felipe-berger-website}
OPENAI=${OPENAI:-fberger-personal-oai}
SITE_URL=${SITE_URL:-https://felipeberger.dev}
GH_REPO=${GH_REPO:-felipeberger/RAG-Personal-Website}
DEPLOY_APP=${DEPLOY_APP:-sp-personal-site-deploy}
ROLE_RETRY_DELAY=${ROLE_RETRY_DELAY:-15}
EMBEDDING_DEPLOYMENT=text-embedding-3-small
CHAT_DEPLOYMENT=chat
SWA_ROLE="Personal site Static Web App token reader"

app="" dry_run=false

die() { printf 'error: %s\n' "$1" >&2; exit 2; }
step() { printf '\n== %s\n' "$*"; }
note() { printf '   %s\n' "$*"; }

while [ $# -gt 0 ]; do
  case $1 in
    -h | --help) usage; exit 0 ;;
    --dry-run) dry_run=true; shift ;;
    --app)
      [ $# -ge 2 ] || die "--app needs a value"
      app=$2
      shift 2
      ;;
    *) die "unknown argument '$1' (see --help)" ;;
  esac
done
[ -n "$app" ] || die "--app is required (see --help)"
[[ $app =~ ^[a-z0-9]([a-z0-9-]{0,58}[a-z0-9])?$ ]] || die "--app must be lowercase letters, digits and hyphens (got '$app')"
command -v az >/dev/null || die "the Azure CLI (az) is not installed"

# run COMMAND...: runs a change, or only prints it with --dry-run. Reads call az directly.
run() {
  if $dry_run; then
    printf '   + %s\n' "$*"
  else
    "$@"
  fi
}

# --- Preconditions (reads only) -------------------------------------------------------------------------------

step "Checking the existing resources"
sub=$(az account show --query id -o tsv 2>/dev/null) || die "not signed in: run 'az login'"
tenant=$(az account show --query tenantId -o tsv)
note "subscription $sub"
az group show -n "$RG" >/dev/null 2>&1 || die "resource group $RG does not exist"
openai_id=$(az cognitiveservices account show -g "$RG" -n "$OPENAI" --query id -o tsv 2>/dev/null) ||
  die "OpenAI resource $OPENAI not found in $RG"
openai_endpoint=$(az cognitiveservices account show -g "$RG" -n "$OPENAI" --query properties.endpoint -o tsv)
note "OpenAI endpoint $openai_endpoint"

swa_id="/subscriptions/$sub/resourceGroups/$RG/providers/Microsoft.Web/staticSites/$SWA"
swa_state=$(az rest --method get --url "https://management.azure.com$swa_id?api-version=2023-12-01" \
  --query "[properties.deploymentAuthPolicy, properties.repositoryUrl || 'none']" -o tsv 2>/dev/null | paste -sd' ') ||
  die "Static Web App $SWA not found in $RG: create it first (see the owner checklist)"
# Only the policy matters. The repository fields are empty on a new app and are filled in by the deploy action on the
# first deployment (provider GitHub, branch main); that is metadata and does not change how deploys authenticate.
[ "${swa_state%% *}" = "DeploymentToken" ] ||
  die "Static Web App $SWA must use the deployment-token policy (found: $swa_state)"
note "Static Web App $SWA uses the deployment token"

# The federated credential's subject must equal, character for character, what GitHub puts in the workflow's token.
# Repositories on GitHub's "immutable subject" setting (new ones, and this one) use numeric ids, which cannot be
# taken over by re-creating a deleted repository name: repo:OWNER@OWNER_ID/REPO@REPO_ID:environment:production. The
# ids are read from the public GitHub API (no token). A repository that still uses names needs OIDC_SUBJECT set to
# repo:OWNER/REPO:environment:production. If a login ever fails with AADSTS700213, the error prints the exact subject.
if [ -n "${OIDC_SUBJECT:-}" ]; then
  subject=$OIDC_SUBJECT
else
  github_ids=$(az rest --method get --skip-authorization-header --url "https://api.github.com/repos/$GH_REPO" \
    --query "[owner.login, owner.id, name, id]" -o tsv 2>/dev/null | paste -sd' ') || github_ids=""
  read -r gh_owner gh_owner_id gh_name gh_id <<<"$github_ids" || true
  [ -n "${gh_id:-}" ] || die "could not read $GH_REPO from the GitHub API; set OIDC_SUBJECT yourself (see the comment in the script)"
  subject="repo:$gh_owner@$gh_owner_id/$gh_name@$gh_id:environment:production"
fi
note "federated credential subject $subject"

# A subscription must have each resource provider registered before it can use it; a brand-new one often has
# Microsoft.Insights (diagnostic settings) missing. Registering is free and harmless.
step "Resource providers"
for provider in Microsoft.Web Microsoft.OperationalInsights Microsoft.Insights Microsoft.CognitiveServices Microsoft.Authorization; do
  state=$(az provider show -n "$provider" --query registrationState -o tsv 2>/dev/null || true)
  if [ "$state" = "Registered" ]; then
    note "$provider registered"
  else
    run az provider register --namespace "$provider" --wait
  fi
done

webapp_id="/subscriptions/$sub/resourceGroups/$RG/providers/Microsoft.Web/sites/$app"
workspace_id="/subscriptions/$sub/resourceGroups/$RG/providers/Microsoft.OperationalInsights/workspaces/$WORKSPACE"

# --- Azure resources ------------------------------------------------------------------------------------------

step "Log Analytics workspace $WORKSPACE (30 days)"
if az monitor log-analytics workspace show -g "$RG" -n "$WORKSPACE" >/dev/null 2>&1; then
  note "exists"
else
  run az monitor log-analytics workspace create -g "$RG" -n "$WORKSPACE" -l "$LOCATION" --retention-time 30 -o none
fi

step "App Service plan $PLAN (Linux, B1, one instance)"
if az appservice plan show -g "$RG" -n "$PLAN" >/dev/null 2>&1; then
  note "exists"
else
  run az appservice plan create -g "$RG" -n "$PLAN" -l "$LOCATION" --is-linux --sku B1 --number-of-workers 1 -o none
fi

step "Web app $app (.NET 10, HTTPS only, no slots)"
if az webapp show -g "$RG" -n "$app" >/dev/null 2>&1; then
  note "exists"
else
  run az webapp create -g "$RG" -p "$PLAN" -n "$app" --runtime "DOTNETCORE:10.0" --https-only true -o none
fi
run az webapp config set -g "$RG" -n "$app" --always-on true --min-tls-version 1.2 --ftps-state Disabled \
  --http20-enabled true -o none
run az webapp identity assign -g "$RG" -n "$app" -o none

step "App settings (no secrets; AllowedHosts lists only the default host name)"
run az webapp config appsettings set -g "$RG" -n "$app" -o none --settings \
  "AzureOpenAI__Endpoint=$openai_endpoint" \
  "AzureOpenAI__EmbeddingDeployment=$EMBEDDING_DEPLOYMENT" \
  "AzureOpenAI__ChatDeployment=$CHAT_DEPLOYMENT" \
  "AzureOpenAI__AllowedOrigins__0=$SITE_URL" \
  "Hosting__TrustForwardedHeaders=true" \
  "AllowedHosts=$app.azurewebsites.net"

step "Console logs to the workspace (no Application Insights)"
if az monitor diagnostic-settings show --name console-logs --resource "$webapp_id" >/dev/null 2>&1; then
  note "exists"
else
  run az monitor diagnostic-settings create --name console-logs --resource "$webapp_id" --workspace "$workspace_id" \
    --logs '[{"category":"AppServiceConsoleLogs","enabled":true}]' -o none
fi

# assign_role PRINCIPAL_ID ROLE SCOPE: grants a service principal a role unless it already has it. A role or a
# service principal created a moment ago is not always visible yet ("Role '...' doesn't exist", "Principal ... does
# not exist"), so a failed assignment is retried for about two minutes before the script gives up.
assign_role() {
  local principal=$1 role=$2 scope=$3 existing attempt=1
  existing=$(az role assignment list --assignee-object-id "$principal" --role "$role" --scope "$scope" \
    --query "[0].id" -o tsv 2>/dev/null || true)
  if [ -n "$existing" ]; then
    note "$role already assigned"
    return 0
  fi
  until run az role assignment create --assignee-object-id "$principal" --assignee-principal-type ServicePrincipal \
    --role "$role" --scope "$scope" -o none; do
    if [ "$attempt" -ge 8 ]; then
      printf 'error: could not assign %s after %d attempts\n' "$role" "$attempt" >&2
      return 1
    fi
    note "not visible yet, trying again in ${ROLE_RETRY_DELAY}s ($attempt of 8)"
    sleep "$ROLE_RETRY_DELAY"
    attempt=$((attempt + 1))
  done
}

step "The web app's managed identity may call the OpenAI deployments"
if $dry_run && ! az webapp show -g "$RG" -n "$app" >/dev/null 2>&1; then
  api_principal="<principal-id-of-$app>"
else
  api_principal=$(az webapp identity show -g "$RG" -n "$app" --query principalId -o tsv)
fi
assign_role "$api_principal" "Cognitive Services OpenAI User" "$openai_id"

# --- The identity GitHub Actions signs in with (OIDC, no client secret) ---------------------------------------

step "Entra app registration $DEPLOY_APP with a federated credential (no secret)"
client_id=$(az ad app list --display-name "$DEPLOY_APP" --query "[0].appId" -o tsv)
if [ -n "$client_id" ]; then
  note "app registration exists ($client_id)"
else
  if $dry_run; then
    client_id="<client-id>"
  fi
  run az ad app create --display-name "$DEPLOY_APP" -o none
  if ! $dry_run; then
    client_id=$(az ad app list --display-name "$DEPLOY_APP" --query "[0].appId" -o tsv)
  fi
fi
if [ "$client_id" != "<client-id>" ] && [ -n "$(az ad sp list --filter "appId eq '$client_id'" --query "[0].id" -o tsv)" ]; then
  note "service principal exists"
else
  run az ad sp create --id "$client_id" -o none
fi
credential=$(printf '{"name":"github-production","issuer":"https://token.actions.githubusercontent.com","subject":"%s","audiences":["api://AzureADTokenExchange"]}' "$subject")
current_subject=""
if [ "$client_id" != "<client-id>" ]; then
  current_subject=$(az ad app federated-credential list --id "$client_id" --query "[?name=='github-production'].subject | [0]" -o tsv)
fi
if [ "$current_subject" = "$subject" ]; then
  note "federated credential exists"
elif [ -n "$current_subject" ]; then
  note "federated credential has a different subject ($current_subject): updating it"
  run az ad app federated-credential update --id "$client_id" --federated-credential-id github-production \
    --parameters "{\"subject\":\"$subject\"}" -o none
else
  run az ad app federated-credential create --id "$client_id" --parameters "$credential" -o none
fi
if [ "$client_id" = "<client-id>" ]; then
  deploy_principal="<service-principal-object-id>"
else
  deploy_principal=$(az ad sp list --filter "appId eq '$client_id'" --query "[0].id" -o tsv)
fi

step "Roles for the deploy identity: only the web app and the Static Web App token"
assign_role "$deploy_principal" "Website Contributor" "$webapp_id"
if [ -n "$(az role definition list --custom-role-only true --name "$SWA_ROLE" --query "[0].name" -o tsv)" ]; then
  note "custom role '$SWA_ROLE' exists"
else
  role_json=$(printf '{"Name":"%s","IsCustom":true,"Description":"Read the Static Web App and list its deployment token. Used by the deploy workflow.","Actions":["Microsoft.Web/staticSites/read","Microsoft.Web/staticSites/listSecrets/action"],"NotActions":[],"AssignableScopes":["%s"]}' "$SWA_ROLE" "$swa_id")
  run az role definition create --role-definition "$role_json" -o none
fi
assign_role "$deploy_principal" "$SWA_ROLE" "$swa_id"

# --- What is left for the owner -------------------------------------------------------------------------------

step "Done. Set these GitHub repository variables (Settings > Secrets and variables > Actions > Variables)"
cat <<EOF
   AZURE_CLIENT_ID=$client_id
   AZURE_TENANT_ID=$tenant
   AZURE_SUBSCRIPTION_ID=$sub
   AZURE_RESOURCE_GROUP=$RG
   API_APP_NAME=$app
   API_URL=https://$app.azurewebsites.net
   SWA_NAME=$SWA
   SITE_URL=$SITE_URL
   (and DEPLOY_ENABLED=true last, when you are ready)

Not done by this script: the GitHub 'production' environment, the budget alert, tokens-per-minute quotas,
and the first deploy. Role assignments can take a few minutes to take effect.
EOF
