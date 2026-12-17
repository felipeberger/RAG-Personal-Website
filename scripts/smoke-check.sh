#!/usr/bin/env bash
# Post-deploy smoke checks for the personal site: the API (App Service) and the web app (Static Web Apps).
# Needs only bash, curl, awk, sed, grep and sort. Exit codes: 0 all checks passed, 1 a check failed, 2 usage error.
#
#   scripts/smoke-check.sh --api https://api.example.com --site https://felipeberger.dev --dist web/dist
#   scripts/smoke-check.sh --api http://localhost:5000 --origin http://localhost:5173   # against `dotnet run --project api`
#
# It never calls the model unless --chat-probe is given. The API's AllowedHosts fails closed, so --api must use the
# real host name (not an IP address or another alias). See "Deployment" in AGENTS.md.
set -uo pipefail

usage() {
  cat <<'EOF'
Usage: smoke-check.sh [--api URL] [--site URL] [options]

  --api URL            API origin, e.g. https://api.example.com (http only for localhost)
  --site URL           site origin to fetch, e.g. https://felipeberger.dev
  --origin URL         public site origin used for the CORS and canonical checks (default: --site;
                       required when only --api is given)
  --dist DIR           the page must reference the same /assets/ files as DIR/index.html (needs --site)
  --expect-chunks N    /health must report exactly N chunks (needs --api)
  --chat-probe         also ask one real question through /api/chat (one model call; needs --api)
  --retries N          attempts for the wait-for-it checks (default 8)
  --delay S            first wait between attempts in seconds, doubled up to 30 (default 5)
  -h, --help           show this help
EOF
}

api="" site="" origin="" dist="" expect_chunks="" chat_probe=false
retries=8 delay=5 wait_s=5
other_origin="https://smoke-check.invalid"
failures=0

tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT

die() { printf 'error: %s\n' "$1" >&2; exit 2; }
log() { printf '%s\n' "$*"; }
pass() { printf 'ok    %s\n' "$*"; }
fail() { printf 'FAIL  %s\n' "$*" >&2; failures=$((failures + 1)); }

# normalize_origin FLAG VALUE: prints the origin without a trailing slash, or exits 2.
normalize_origin() {
  local value=${2%/}
  [[ $value =~ ^https?://[A-Za-z0-9.-]+(:[0-9]+)?$ ]] || die "$1 must be an origin such as https://example.com (got '$2')"
  if [[ $value == http://* ]] && ! [[ $value =~ ^http://(localhost|127\.0\.0\.1)(:[0-9]+)?$ ]]; then
    die "$1: plain http is only accepted for localhost (got '$2')"
  fi
  printf '%s' "$value"
}

while [ $# -gt 0 ]; do
  case $1 in
    -h | --help) usage; exit 0 ;;
    --chat-probe) chat_probe=true; shift ;;
    --api | --site | --origin | --dist | --expect-chunks | --retries | --delay)
      [ $# -ge 2 ] || die "$1 needs a value"
      case $1 in
        --api) api=$2 ;;
        --site) site=$2 ;;
        --origin) origin=$2 ;;
        --dist) dist=$2 ;;
        --expect-chunks) expect_chunks=$2 ;;
        --retries) retries=$2 ;;
        --delay) delay=$2 ;;
      esac
      shift 2
      ;;
    *) die "unknown argument '$1' (see --help)" ;;
  esac
done

[ -n "$api$site" ] || die "give --api, --site or both (see --help)"
[[ $retries =~ ^[1-9][0-9]*$ ]] || die "--retries must be a positive integer"
[[ $delay =~ ^[1-9][0-9]*$ ]] || die "--delay must be a positive integer"
[ -z "$expect_chunks" ] || [[ $expect_chunks =~ ^[0-9]+$ ]] || die "--expect-chunks must be a number"
[ -z "$api" ] || api=$(normalize_origin --api "$api") || exit 2
[ -z "$site" ] || site=$(normalize_origin --site "$site") || exit 2
[ -n "$origin" ] || origin=$site
[ -n "$origin" ] || die "--origin is required when only --api is given"
origin=$(normalize_origin --origin "$origin") || exit 2
[ -z "$dist" ] || [ -n "$site" ] || die "--dist needs --site"
[ -z "$dist" ] || [ -f "$dist/index.html" ] || die "--dist: $dist/index.html not found"
[ -z "$expect_chunks" ] || [ -n "$api" ] || die "--expect-chunks needs --api"
[ "$chat_probe" = false ] || [ -n "$api" ] || die "--chat-probe needs --api"

# http METHOD URL [curl args...]: prints the status code (000 when nothing answered); the body and the headers of
# the last request are in $tmp/body and $tmp/headers.
http() {
  local method=$1 url=$2
  shift 2
  : >"$tmp/body"
  : >"$tmp/headers"
  curl --silent --show-error --max-time 20 --request "$method" --output "$tmp/body" \
    --dump-header "$tmp/headers" --write-out '%{http_code}' "$@" "$url" 2>/dev/null || true
}

# header NAME: the value of the last response header with that name in the last request (empty when absent).
header() {
  awk -v name="$(printf '%s' "$1" | tr '[:upper:]' '[:lower:]')" '
    { line = $0; sub(/\r$/, "", line); i = index(line, ":") }
    i > 0 && tolower(substr(line, 1, i - 1)) == name { v = substr(line, i + 1); sub(/^[ \t]+/, "", v) }
    END { print v }' "$tmp/headers"
}

# retry_wait ATTEMPT REASON: sleeps with backoff; returns 1 when the attempts are used up.
retry_wait() {
  [ "$1" -lt "$retries" ] || return 1
  log "wait  $2 (attempt $1 of $retries); next try in ${wait_s}s"
  sleep "$wait_s"
  wait_s=$((wait_s * 2 > 30 ? 30 : wait_s * 2))
}

# assets_in FILE: the sorted, unique src/href attributes that point into /assets/.
assets_in() { grep -oE '(src|href)="/assets/[^"]+"' "$1" | sort -u || true; }

# ---------- API ----------

check_health() {
  local attempt=1 status body chunks
  wait_s=$delay
  while :; do
    status=$(http GET "$api/health")
    case $status in
      200) break ;;
      400)
        fail "GET /health answered 400: the API host name is probably missing from AllowedHosts (it must list '${api#*://}')"
        return
        ;;
    esac
    retry_wait "$attempt" "GET /health answered $status" || { fail "GET /health never answered 200 (last: $status)"; return; }
    attempt=$((attempt + 1))
  done
  body=$(cat "$tmp/body")
  if ! grep -Eq '"status" *: *"ok"' <<<"$body"; then
    fail "/health did not report status ok: $body"
    return
  fi
  chunks=$(printf '%s' "$body" | sed -n 's/.*"chunks" *: *\([0-9][0-9]*\).*/\1/p')
  if [ -n "$expect_chunks" ] && [ "$chunks" != "$expect_chunks" ]; then
    fail "/health reports $chunks chunks, expected $expect_chunks (is the deployed data/index.json the committed one?)"
    return
  fi
  pass "GET /health: status ok, ${chunks:-?} chunks"
}

check_https_only() {
  local status
  [[ $api == https://* ]] || return 0
  status=$(http GET "http://${api#https://}/health")
  case $status in
    2??) fail "plain http answered $status: HTTPS Only is not enforced" ;;
    *) pass "plain http is not served (status $status)" ;;
  esac
}

check_cors() {
  local status acao methods
  status=$(http OPTIONS "$api/api/chat" -H "Origin: $origin" \
    -H 'Access-Control-Request-Method: POST' -H 'Access-Control-Request-Headers: content-type')
  acao=$(header access-control-allow-origin)
  methods=$(header access-control-allow-methods)
  if { [ "$status" = 204 ] || [ "$status" = 200 ]; } && [ "$acao" = "$origin" ] && [[ $methods == *POST* ]]; then
    pass "CORS preflight allows $origin"
  else
    fail "CORS preflight from $origin: status $status, allow-origin '$acao', allow-methods '$methods' (check AzureOpenAI__AllowedOrigins__0)"
  fi

  status=$(http OPTIONS "$api/api/chat" -H "Origin: $other_origin" \
    -H 'Access-Control-Request-Method: POST' -H 'Access-Control-Request-Headers: content-type')
  acao=$(header access-control-allow-origin)
  if [ -z "$acao" ]; then
    pass "CORS preflight from another origin gets no allow-origin header (status $status)"
  else
    fail "CORS preflight from $other_origin was answered with allow-origin '$acao'"
  fi
}

# A request the API rejects before it reaches Azure OpenAI: proves host filtering, routing, the rate limiter and CORS.
check_chat_routing() {
  local status acao
  status=$(http POST "$api/api/chat" -H "Origin: $origin" -H 'Content-Type: application/json' --data '{}')
  acao=$(header access-control-allow-origin)
  case $status in
    400)
      if grep -q '"error"' "$tmp/body" && [ "$acao" = "$origin" ]; then
        pass "POST /api/chat with an empty body answers 400 with the allow-origin header"
      else
        fail "POST /api/chat answered 400 but without an error body or the allow-origin header ('$acao')"
      fi
      ;;
    429) fail "POST /api/chat answered 429: this address hit the rate limit; wait a minute and run again" ;;
    *) fail "POST /api/chat with an empty body answered $status, expected 400" ;;
  esac
}

# The only check that reaches Azure OpenAI (one retrieval and one answer). Opt in with --chat-probe.
check_chat_probe() {
  local status
  status=$(http POST "$api/api/chat" -H "Origin: $origin" -H 'Content-Type: application/json' --max-time 60 \
    --data '{"messages":[{"role":"user","content":"Where is Felipe based?"}]}')
  if [ "$status" = 200 ] && grep -q '^event: done' "$tmp/body" && ! grep -q '^event: error' "$tmp/body"; then
    pass "a real question was answered (event: done)"
  else
    fail "chat probe: status $status, no clean 'event: done' (managed identity role? deployment names?)"
  fi
}

# ---------- Site ----------

check_site() {
  local attempt=1 status reason want="" got="" csp connect canonical assets asset ctype
  [ -z "$dist" ] || want=$(assets_in "$dist/index.html")
  wait_s=$delay
  while :; do
    status=$(http GET "$site/")
    reason=""
    if [ "$status" != 200 ]; then
      reason="GET / answered $status"
    elif [ -n "$dist" ]; then
      got=$(assets_in "$tmp/body")
      [ "$got" = "$want" ] || reason="GET / still serves another build than $dist"
    fi
    [ -z "$reason" ] && break
    retry_wait "$attempt" "$reason" || { fail "$reason"; return; }
    attempt=$((attempt + 1))
  done
  pass "GET $site/ answers 200${dist:+ and serves the build from $dist}"
  cp "$tmp/body" "$tmp/page.html"

  csp=$(header content-security-policy)
  if [ -z "$csp" ]; then
    fail "no Content-Security-Policy header"
  else
    case $csp in *"default-src 'none'"*) pass "CSP starts from default-src 'none'" ;; *) fail "CSP lacks default-src 'none'" ;; esac
    if grep -Eq "'unsafe-(inline|eval)'" <<<"$csp"; then fail "CSP allows 'unsafe-inline' or 'unsafe-eval'"; fi
    if [ -n "$api" ]; then
      connect=$(printf '%s' "$csp" | tr ';' '\n' | sed 's/^ *//' | grep -E '^connect-src( |$)' || true)
      case " $connect " in
        *" $api "*) pass "CSP connect-src names the API origin $api" ;;
        *) fail "CSP connect-src does not name $api (got: ${connect:-none}); was the site built with VITE_API_URL?" ;;
      esac
    fi
  fi
  if [ "$(header x-content-type-options | tr '[:upper:]' '[:lower:]')" = nosniff ]; then
    pass "X-Content-Type-Options: nosniff"
  else
    fail "X-Content-Type-Options: nosniff is missing"
  fi

  canonical=$(tr '\n' ' ' <"$tmp/page.html" | grep -oE '<link[^>]*rel="canonical"[^>]*>' || true)
  if grep -qF "href=\"$origin/\"" <<<"$canonical"; then
    pass "canonical link is $origin/"
  else
    fail "canonical link $origin/ not found (was the site built with VITE_SITE_URL?)"
  fi

  assets=$(assets_in "$tmp/page.html" | sed -E 's/^(src|href)="(.*)"$/\2/')
  if [ -z "$assets" ]; then
    fail "the page references no /assets/ file"
  elif ! grep -q '\.js$' <<<"$assets"; then
    fail "the page references no /assets/ JavaScript bundle"
  fi
  for asset in $assets; do
    status=$(http GET "$site$asset")
    ctype=$(header content-type)
    if [ "$status" = 200 ] && [[ $ctype != text/html* ]]; then
      pass "GET $asset answers 200 ($ctype)"
    else
      fail "GET $asset answered $status (${ctype:-no content type})"
    fi
  done
}

if [ -n "$api" ]; then
  check_health
  check_https_only
  check_cors
  check_chat_routing
  if [ "$chat_probe" = true ]; then check_chat_probe; fi
fi
if [ -n "$site" ]; then check_site; fi

if [ "$failures" -gt 0 ]; then
  printf '\n%s check(s) failed\n' "$failures" >&2
  exit 1
fi
log "all checks passed"
