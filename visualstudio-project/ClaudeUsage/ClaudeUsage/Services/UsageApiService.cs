using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using ClaudeUsage.Models;

namespace ClaudeUsage.Services;

public class UsageApiService
{
    private static readonly HttpClient _httpClient = new();
    private const string UsageApiUrl = "https://api.anthropic.com/api/oauth/usage";
    private const int MaxRetries = 5;

    private static string? _cachedClaudeCodeVersion;

    private static string GetClaudeCodeVersion()
    {
        if (_cachedClaudeCodeVersion != null)
            return _cachedClaudeCodeVersion;

        try
        {
            // Try native Windows first via cmd.exe so PATHEXT resolves the npm
            // `claude.cmd` shim (a bare Process.Start("claude") uses CreateProcess,
            // which ignores PATHEXT and silently misses .cmd installs). Only fall
            // back to WSL if it's actually installed — invoking wsl.exe on a system
            // without WSL triggers the Windows "install WSL" prompt (issue #4).
            var version = TryGetVersionFromProcess("cmd.exe", "/c claude --version");
            if (version == null && IsWslInstalled())
            {
                version = TryGetVersionFromProcess("wsl", "claude --version");
            }
            version ??= TryGetVersionFromVsCodeExtensions();

            _cachedClaudeCodeVersion = version ?? "2.1.100";
            DiagLog.Write($"Claude Code version for User-Agent: {_cachedClaudeCodeVersion}{(version == null ? " (fallback)" : "")}");
            System.Diagnostics.Debug.WriteLine($"Claude Code version detected: {_cachedClaudeCodeVersion}");
        }
        catch
        {
            _cachedClaudeCodeVersion = "2.1.100";
            System.Diagnostics.Debug.WriteLine("Claude Code version detection failed, using fallback 2.1.100");
        }

        return _cachedClaudeCodeVersion;
    }

    /// <summary>
    /// Returns true only when at least one WSL distribution is registered.
    /// Reads the Lxss registry key (a passive check) instead of executing
    /// wsl.exe, which on a WSL-less machine pops the OS install prompt (issue #4).
    /// </summary>
    private static bool IsWslInstalled()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\Lxss");
            return key != null && key.GetSubKeyNames().Length > 0;
        }
        catch
        {
            return false;
        }
    }

    private static string? TryGetVersionFromProcess(string fileName, string arguments)
    {
        try
        {
            using var process = new System.Diagnostics.Process();
            process.StartInfo = new System.Diagnostics.ProcessStartInfo
            {
                FileName = fileName,
                Arguments = arguments,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            process.Start();
            var output = process.StandardOutput.ReadToEnd().Trim();
            var error = process.StandardError.ReadToEnd().Trim();
            process.WaitForExit(5000);

            // Extract the first dotted-version substring anywhere in the output.
            // Handles "1.2.3", "claude-code 1.2.3", and the current Claude Code
            // format "2.1.143 (Claude Code)" (the old last-token parser picked
            // "Code)" and gave up, falling back to a throttled User-Agent).
            var match = System.Text.RegularExpressions.Regex.Match(output, @"\d+\.\d+(?:\.\d+)*");
            if (match.Success)
                return match.Value;

            System.Diagnostics.Debug.WriteLine(
                $"Version detection: no version in output from '{fileName} {arguments}'. stdout='{output}' stderr='{error}'");
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Version detection failed for '{fileName}': {ex.Message}");
        }

        return null;
    }

    private static string Truncate(string s, int max) =>
        s.Length <= max ? s : s[..max] + "…";

    /// <summary>Seconds the server asked us to wait after the last 429; null when the last fetch was not rate limited.</summary>
    public static int? LastRetryAfterSeconds { get; private set; }

    private static int? GetRetryAfterSeconds(HttpResponseMessage response)
    {
        var ra = response.Headers.RetryAfter;
        if (ra == null) return null;
        if (ra.Delta.HasValue) return (int)Math.Ceiling(ra.Delta.Value.TotalSeconds);
        if (ra.Date.HasValue) return Math.Max(0, (int)Math.Ceiling((ra.Date.Value - DateTimeOffset.UtcNow).TotalSeconds));
        return null;
    }

    /// <summary>
    /// Claude Code installed only as the VS Code extension has no `claude` on PATH;
    /// take the version from the newest anthropic.claude-code-X.Y.Z-* extension folder.
    /// </summary>
    private static string? TryGetVersionFromVsCodeExtensions()
    {
        try
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            Version? best = null;
            foreach (var root in new[] { ".vscode", ".vscode-insiders", ".cursor", ".windsurf" })
            {
                var dir = System.IO.Path.Combine(home, root, "extensions");
                if (!System.IO.Directory.Exists(dir)) continue;
                foreach (var ext in System.IO.Directory.GetDirectories(dir, "anthropic.claude-code-*"))
                {
                    var m = System.Text.RegularExpressions.Regex.Match(
                        System.IO.Path.GetFileName(ext), @"^anthropic\.claude-code-(\d+\.\d+\.\d+)");
                    if (m.Success && Version.TryParse(m.Groups[1].Value, out var v) && (best == null || v > best))
                        best = v;
                }
            }
            return best?.ToString();
        }
        catch
        {
            return null;
        }
    }

    // Every caller (timer, hook "task_complete", tray menu, refresh button) goes
    // through this gate, so a busy Claude Code session cannot hammer the endpoint.
    private static readonly TimeSpan MinRequestSpacing = TimeSpan.FromSeconds(60);
    private static DateTime _lastRequestUtc = DateTime.MinValue;
    private static DateTime _blockedUntilUtc = LoadBlockedUntil();

    // Survives restarts: restarting the app must not knock on a blocked endpoint.
    private static readonly string BlockFile = System.IO.Path.Combine(
        System.IO.Path.GetDirectoryName(DiagLog.LogPath)!, "blocked-until.txt");

    private static DateTime LoadBlockedUntil()
    {
        try
        {
            var path = System.IO.Path.Combine(
                System.IO.Path.GetDirectoryName(DiagLog.LogPath)!, "blocked-until.txt");
            if (System.IO.File.Exists(path)
                && DateTime.TryParse(System.IO.File.ReadAllText(path).Trim(), null,
                    System.Globalization.DateTimeStyles.RoundtripKind, out var t))
                return t.ToUniversalTime();
        }
        catch { }
        return DateTime.MinValue;
    }

    private static void SaveBlockedUntil()
    {
        try
        {
            System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(BlockFile)!);
            System.IO.File.WriteAllText(BlockFile, _blockedUntilUtc.ToString("o"));
        }
        catch { }
    }

    /// <summary>When the server's rate-limit block ends, or null when not blocked.</summary>
    public static DateTime? BlockedUntilLocal =>
        _blockedUntilUtc > DateTime.UtcNow ? _blockedUntilUtc.ToLocalTime() : null;

    /// <summary>True when the last GetUsageAsync returned null without asking the server.</summary>
    public static bool LastCallSkipped { get; private set; }

    public static async Task<UsageData?> GetUsageAsync()
    {
        var now = DateTime.UtcNow;
        LastCallSkipped = now < _blockedUntilUtc || now - _lastRequestUtc < MinRequestSpacing;
        if (LastCallSkipped)
            return null;
        _lastRequestUtc = now;

        var token = await CredentialService.GetAccessTokenAsync();
        if (string.IsNullOrEmpty(token))
        {
            DiagLog.Write($"no access token (credentials: {CredentialService.GetCredentialsPath() ?? "not found"})");
            return null;
        }

        var claudeVersion = GetClaudeCodeVersion();

        for (int attempt = 0; attempt <= MaxRetries; attempt++)
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, UsageApiUrl);
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                request.Headers.Add("User-Agent", $"claude-code/{claudeVersion}");
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                request.Headers.Add("anthropic-beta", "oauth-2025-04-20");

                System.Diagnostics.Debug.WriteLine($"Request: User-Agent=claude-code/{claudeVersion}, Token={token?[..Math.Min(20, token.Length)]}...");

                var response = await _httpClient.SendAsync(request);

                if (response.IsSuccessStatusCode)
                {
                    LastRetryAfterSeconds = null;
                    var json = await response.Content.ReadAsStringAsync();
                    System.Diagnostics.Debug.WriteLine($"API Response: {json}");
                    return JsonSerializer.Deserialize<UsageData>(json);
                }

                var statusCode = (int)response.StatusCode;
                var errorBody = await response.Content.ReadAsStringAsync();
                System.Diagnostics.Debug.WriteLine(
                    $"API Error (attempt {attempt + 1}/{MaxRetries + 1}): {response.StatusCode} - {errorBody}");
                var retryAfter = response.Headers.RetryAfter?.ToString();
                DiagLog.Write(
                    $"usage API {statusCode} (attempt {attempt + 1}/{MaxRetries + 1}, UA claude-code/{claudeVersion}" +
                    (retryAfter != null ? $", retry-after {retryAfter}" : "") +
                    $"): {Truncate(errorBody, 500)}");

                // 429: do not retry in a burst — the server names the wait in Retry-After,
                // and every early request extends the block. Let the poll timer wait it out.
                if (statusCode == 429)
                {
                    LastRetryAfterSeconds = GetRetryAfterSeconds(response) ?? 300;
                    _blockedUntilUtc = DateTime.UtcNow.AddSeconds(LastRetryAfterSeconds.Value);
                    SaveBlockedUntil();
                    return null;
                }

                // Retry on 5xx (server error)
                if (statusCode >= 500 && attempt < MaxRetries)
                {
                    var delay = TimeSpan.FromSeconds(Math.Pow(2, attempt)); // 1s, 2s, 4s, 8s, 16s
                    System.Diagnostics.Debug.WriteLine($"Retrying in {delay.TotalSeconds}s...");
                    await Task.Delay(delay);
                    continue;
                }

                return null;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine(
                    $"Exception in GetUsageAsync (attempt {attempt + 1}/{MaxRetries + 1}): {ex.Message}");
                System.Diagnostics.Debug.WriteLine($"Stack trace: {ex.StackTrace}");
                DiagLog.Write($"usage API exception (attempt {attempt + 1}/{MaxRetries + 1}): {ex.GetType().Name}: {ex.Message}");

                // Only retry transient transport failures. A JsonException (or any
                // non-network error) means the request SUCCEEDED but we mis-parsed —
                // retrying just hammers the endpoint into a self-inflicted 429.
                var transient = ex is System.Net.Http.HttpRequestException or TaskCanceledException;
                if (transient && attempt < MaxRetries)
                {
                    var delay = TimeSpan.FromSeconds(Math.Pow(2, attempt));
                    await Task.Delay(delay);
                    continue;
                }

                return null;
            }
        }

        return null;
    }
}
