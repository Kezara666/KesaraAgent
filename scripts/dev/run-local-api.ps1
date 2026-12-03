# Runs the API locally on port 5055 with the model provider and token settings.
# Values come from .env in the repo root (git-ignored). Copy .env.example to .env and fill it in.
# Usage: powershell -ExecutionPolicy Bypass -File scripts/dev/run-local-api.ps1
$ErrorActionPreference = "Stop"
$root = Resolve-Path (Join-Path $PSScriptRoot "..\..")
$envFile = Join-Path $root ".env"

if (-not (Test-Path $envFile)) {
    throw "No .env file found. Copy .env.example to .env and fill in the values."
}

foreach ($line in Get-Content $envFile) {
    $trimmed = $line.Trim()
    if ($trimmed -eq "" -or $trimmed.StartsWith("#") -or -not $trimmed.Contains("=")) { continue }
    $key, $value = $trimmed.Split("=", 2)
    [Environment]::SetEnvironmentVariable($key.Trim(), $value.Trim(), "Process")
}

# Providers are enabled only when their settings are in .env. Each one gets its own model profile, in this order:
# NVIDIA NIM first (NIM_API_KEY and NIM_MODEL), then OpenRouter (OPENROUTER_API_KEY and AGENT_MODEL),
# then Ollama (OLLAMA_BASE_URL and OLLAMA_MODEL). Ollama needs no key. Its URL can be local or a tunnel address.
$providers = @(
    @{ Id = "nim"; BaseUrl = "https://integrate.api.nvidia.com/v1"; KeyVariable = "NIM_API_KEY"; ModelVariable = "NIM_MODEL"; ContextVariable = "NIM_CONTEXT_TOKENS"; DefaultContext = "128000" },
    @{ Id = "openrouter"; BaseUrl = "https://openrouter.ai/api/v1"; KeyVariable = "OPENROUTER_API_KEY"; ModelVariable = "AGENT_MODEL"; ContextVariable = "OPENROUTER_CONTEXT_TOKENS"; DefaultContext = "32000" },
    # Google Gemini through its OpenAI-compatible endpoint (GEMINI_API_KEY and GEMINI_MODEL).
    @{ Id = "gemini"; BaseUrl = "https://generativelanguage.googleapis.com/v1beta/openai"; KeyVariable = "GEMINI_API_KEY"; ModelVariable = "GEMINI_MODEL"; ContextVariable = "GEMINI_CONTEXT_TOKENS"; DefaultContext = "1048576" },
    # Local models can think for minutes before they answer, so Ollama waits 300 seconds per call unless OLLAMA_TIMEOUT_SECONDS says otherwise.
    # Their thinking also counts toward the answer length, so Ollama gets 8192 output tokens unless OLLAMA_MAX_OUTPUT_TOKENS says otherwise.
    @{ Id = "ollama"; BaseUrlVariable = "OLLAMA_BASE_URL"; KeyVariable = ""; ModelVariable = "OLLAMA_MODEL"; OptionalModel = $true; TimeoutVariable = "OLLAMA_TIMEOUT_SECONDS"; DefaultTimeout = "300"; MaxTokensVariable = "OLLAMA_MAX_OUTPUT_TOKENS"; DefaultMaxTokens = "8192"; ContextVariable = "OLLAMA_CONTEXT_TOKENS"; DefaultContext = "8000" },
    # A ZeroGPU Space (ollama-tester/zerogpu-space). HF_TOKEN is needed only when the Space is private.
    @{ Id = "zerogpu"; BaseUrlVariable = "ZEROGPU_SPACE_URL"; KeyVariable = "HF_TOKEN"; KeyOptional = $true; ModelVariable = "ZEROGPU_MODEL"; Kind = "gradio" }
)

$index = 0
foreach ($provider in $providers) {
    $model = [Environment]::GetEnvironmentVariable($provider.ModelVariable, "Process")
    # Ollama needs no model name here. Its server lists the models it has, and the picker shows them all.
    if ([string]::IsNullOrWhiteSpace($model) -and -not $provider.OptionalModel) { continue }

    $baseUrl = if ($provider.BaseUrlVariable) { [Environment]::GetEnvironmentVariable($provider.BaseUrlVariable, "Process") } else { $provider.BaseUrl }
    if ([string]::IsNullOrWhiteSpace($baseUrl)) { continue }
    # Ollama serves its OpenAI-compatible API under /v1. Add it when the URL does not already end with it.
    $baseUrl = $baseUrl.TrimEnd('/')
    $kind = if ($provider.Kind) { $provider.Kind } else { "openai" }
    if ($kind -eq "openai" -and -not $baseUrl.EndsWith("/v1")) { $baseUrl = "$baseUrl/v1" }

    if ($provider.KeyVariable -and -not $provider.KeyOptional) {
        $key = [Environment]::GetEnvironmentVariable($provider.KeyVariable, "Process")
        if ([string]::IsNullOrWhiteSpace($key)) { continue }
    }

    [Environment]::SetEnvironmentVariable("Agent__Providers__${index}__Id", $provider.Id, "Process")
    [Environment]::SetEnvironmentVariable("Agent__Providers__${index}__BaseUrl", $baseUrl, "Process")
    [Environment]::SetEnvironmentVariable("Agent__Providers__${index}__ApiKeyVariable", $provider.KeyVariable, "Process")
    [Environment]::SetEnvironmentVariable("Agent__Providers__${index}__Kind", $kind, "Process")
    if ($provider.TimeoutVariable) {
        $timeout = [Environment]::GetEnvironmentVariable($provider.TimeoutVariable, "Process")
        if ([string]::IsNullOrWhiteSpace($timeout)) { $timeout = $provider.DefaultTimeout }
        [Environment]::SetEnvironmentVariable("Agent__Providers__${index}__TimeoutSeconds", $timeout, "Process")
    }
    if ($provider.MaxTokensVariable) {
        $maxTokens = [Environment]::GetEnvironmentVariable($provider.MaxTokensVariable, "Process")
        if ([string]::IsNullOrWhiteSpace($maxTokens)) { $maxTokens = $provider.DefaultMaxTokens }
        [Environment]::SetEnvironmentVariable("Agent__Providers__${index}__MaxOutputTokens", $maxTokens, "Process")
    }
    # A profile is the default model for a provider. Providers without one still offer their models in the picker.
    # Ollama is listed last, so the profile indexes stay aligned with the provider indexes.
    if (-not [string]::IsNullOrWhiteSpace($model)) {
        [Environment]::SetEnvironmentVariable("Agent__ModelProfiles__${index}__Id", "$($provider.Id)-main", "Process")
        [Environment]::SetEnvironmentVariable("Agent__ModelProfiles__${index}__ProviderId", $provider.Id, "Process")
        [Environment]::SetEnvironmentVariable("Agent__ModelProfiles__${index}__Model", $model, "Process")
        [Environment]::SetEnvironmentVariable("Agent__ModelProfiles__${index}__SupportsToolCalling", $(if ($env:SUPPORTS_TOOLS) { $env:SUPPORTS_TOOLS } else { "true" }), "Process")
        # The context window used when the provider does not report one. OpenRouter lists each model's window and a
        # running Ollama model reports its own, so these matter mostly for NIM and Gemini. Set *_CONTEXT_TOKENS to change one.
        $context = if ($provider.ContextVariable) { [Environment]::GetEnvironmentVariable($provider.ContextVariable, "Process") } else { $null }
        if ([string]::IsNullOrWhiteSpace($context)) { $context = if ($provider.DefaultContext) { $provider.DefaultContext } else { "8000" } }
        [Environment]::SetEnvironmentVariable("Agent__ModelProfiles__${index}__ContextTokens", $context, "Process")
    }
    $index++
}

if ($index -eq 0) {
    throw "No provider is ready. Set NIM_API_KEY and NIM_MODEL, or OPENROUTER_API_KEY and AGENT_MODEL, in .env."
}

$env:Agent__WorkspaceRoot = if ($env:AGENT_WORKSPACE) { $env:AGENT_WORKSPACE } else { Join-Path $root "workspace" }
$env:Agent__ApiTokenSha256 = [Environment]::GetEnvironmentVariable("API_TOKEN_HASH", "Process")
# Username and password login for the web app. AGENT_PASSWORD_HASH comes from scripts/dev/make-password-hash.py.
$env:Agent__Login__Username = [Environment]::GetEnvironmentVariable("AGENT_USERNAME", "Process")
$env:Agent__Login__PasswordHash = [Environment]::GetEnvironmentVariable("AGENT_PASSWORD_HASH", "Process")
# Step limits per agent run. Empty means the defaults (6 with approvals, 20 in Auto).
$env:Agent__Steps__Approval = [Environment]::GetEnvironmentVariable("AGENT_MAX_STEPS", "Process")
$env:Agent__Steps__Auto = [Environment]::GetEnvironmentVariable("AGENT_AUTO_MAX_STEPS", "Process")
$env:ASPNETCORE_URLS = "http://127.0.0.1:5055"

Set-Location $root
dotnet run --project src/Agent.Api
