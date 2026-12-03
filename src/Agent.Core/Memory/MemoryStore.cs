using System.Text;
using System.Text.RegularExpressions;
using Agent.Core.Workspace;

namespace Agent.Core.Memory;

/// <summary>
/// The agent's lasting memory, two small files in the workspace (FR-11.1). <see cref="MemoryFile"/> holds facts about
/// the environment and lessons learned; <see cref="UserFile"/> holds what the person prefers. Each has a hard character
/// limit so it always fits a small model's prompt. A run sees the files as they were when it started; a change shows up
/// in the next run. Entries are separated by a line with a single "§". Entries that carry invisible characters or look
/// like secrets are refused, because memory goes into every prompt.
/// </summary>
public sealed partial class MemoryStore(IWorkspaceFileSystem workspace)
{
    public const string MemoryTarget = "memory";
    public const string UserTarget = "user";
    public const string MemoryFile = ".agent/MEMORY.md";
    public const string UserFile = ".agent/USER.md";
    public const int MemoryLimit = 2200;
    public const int UserLimit = 1375;

    private const string Separator = "\n§\n";

    /// <summary>The block for the system prompt: both files with how full they are, or an empty string when both are empty.</summary>
    public async Task<string> SnapshotAsync(CancellationToken cancellationToken)
    {
        var memory = await ReadEntriesAsync(MemoryTarget, cancellationToken).ConfigureAwait(false);
        var user = await ReadEntriesAsync(UserTarget, cancellationToken).ConfigureAwait(false);
        if (memory.Count == 0 && user.Count == 0)
        {
            return string.Empty;
        }

        var text = new StringBuilder();
        Append(text, "Your memory (environment facts and lessons)", memory, MemoryLimit);
        Append(text, "What you know about the person", user, UserLimit);
        return text.ToString().TrimEnd();
    }

    /// <summary>Adds an entry. Returns what the model is told.</summary>
    public async Task<string> AddAsync(string target, string content, CancellationToken cancellationToken)
    {
        var entry = Clean(content);
        var entries = await ReadEntriesAsync(target, cancellationToken).ConfigureAwait(false);
        if (entries.Contains(entry, StringComparer.Ordinal))
        {
            return "That entry is already saved.";
        }

        entries.Add(entry);
        return await SaveAsync(target, entries, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Replaces the one entry that contains <paramref name="oldText"/> with <paramref name="content"/>.</summary>
    public async Task<string> PatchAsync(string target, string oldText, string content, CancellationToken cancellationToken)
    {
        var entry = Clean(content);
        var entries = await ReadEntriesAsync(target, cancellationToken).ConfigureAwait(false);
        var index = FindOne(entries, oldText);
        entries[index] = entry;
        return await SaveAsync(target, entries, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Removes the one entry that contains <paramref name="oldText"/>.</summary>
    public async Task<string> RemoveAsync(string target, string oldText, CancellationToken cancellationToken)
    {
        var entries = await ReadEntriesAsync(target, cancellationToken).ConfigureAwait(false);
        entries.RemoveAt(FindOne(entries, oldText));
        return await SaveAsync(target, entries, cancellationToken).ConfigureAwait(false);
    }

    private static int FindOne(List<string> entries, string oldText)
    {
        if (string.IsNullOrWhiteSpace(oldText))
        {
            throw new ArgumentException("Give old_text: a part of the entry to change.");
        }

        var matches = entries
            .Select((entry, index) => (entry, index))
            .Where(item => item.entry.Contains(oldText, StringComparison.Ordinal))
            .ToList();
        return matches.Count switch
        {
            0 => throw new ArgumentException("No entry contains old_text."),
            1 => matches[0].index,
            _ => throw new ArgumentException("More than one entry contains old_text. Give a longer part of the entry."),
        };
    }

    private async Task<string> SaveAsync(string target, List<string> entries, CancellationToken cancellationToken)
    {
        var limit = LimitFor(target);
        var content = string.Join(Separator, entries);
        if (content.Length > limit)
        {
            throw new ArgumentException(
                $"The {target} memory would be {content.Length:N0} of {limit:N0} characters. Make room first: merge or "
                + "shorten entries with action patch, or delete old ones with action remove.");
        }

        var path = PathFor(target);
        if (await ExistsAsync(path, cancellationToken).ConfigureAwait(false))
        {
            await workspace.WriteTextAsync(path, content, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await workspace.CreateTextAsync(path, content, cancellationToken).ConfigureAwait(false);
        }

        return $"Saved. The {target} memory is at {content.Length:N0} of {limit:N0} characters. It is in your prompt from the next run.";
    }

    private async Task<List<string>> ReadEntriesAsync(string target, CancellationToken cancellationToken)
    {
        string text;
        try
        {
            text = await workspace.ReadTextAsync(PathFor(target), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return [];
        }

        return text.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Split(Separator)
            .Select(entry => entry.Trim())
            .Where(entry => entry.Length > 0)
            .ToList();
    }

    private async Task<bool> ExistsAsync(string path, CancellationToken cancellationToken)
    {
        try
        {
            await workspace.ReadTextAsync(path, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
    }

    private static void Append(StringBuilder text, string title, List<string> entries, int limit)
    {
        if (entries.Count == 0)
        {
            return;
        }

        var used = string.Join(Separator, entries).Length;
        text.Append(title).Append(" [").Append(used * 100 / limit).Append("% — ").Append(used.ToString("N0", System.Globalization.CultureInfo.InvariantCulture))
            .Append('/').Append(limit.ToString("N0", System.Globalization.CultureInfo.InvariantCulture)).AppendLine(" chars]:");
        foreach (var entry in entries)
        {
            text.Append("- ").AppendLine(entry.Replace("\n", "\n  ", StringComparison.Ordinal));
        }

        text.AppendLine();
    }

    private static string Clean(string content)
    {
        var entry = content?.Trim() ?? string.Empty;
        if (entry.Length == 0)
        {
            throw new ArgumentException("Give content: the text to save.");
        }

        if (entry.Contains('§', StringComparison.Ordinal))
        {
            throw new ArgumentException("An entry cannot contain the § character.");
        }

        if (InvisibleCharacters().IsMatch(entry))
        {
            throw new ArgumentException("An entry cannot contain invisible characters.");
        }

        if (SecretLike().IsMatch(entry))
        {
            throw new ArgumentException("That looks like a secret (a key, token, or password). Secrets are never saved to memory.");
        }

        return entry;
    }

    private static string PathFor(string target) => target switch
    {
        MemoryTarget => MemoryFile,
        UserTarget => UserFile,
        _ => throw new ArgumentException($"target must be '{MemoryTarget}' or '{UserTarget}'."),
    };

    private static int LimitFor(string target) => target == UserTarget ? UserLimit : MemoryLimit;

    [GeneratedRegex(@"[​-‏‪-‮⁠-⁤﻿]", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex InvisibleCharacters();

    [GeneratedRegex(
        @"(?i)(api[_-]?key|secret|token|password|passwd)\s*[:=]\s*\S{6,}|\b(sk|pk|ghp|gho|xox[abp])[-_][A-Za-z0-9_\-]{16,}|-----BEGIN [A-Z ]*PRIVATE KEY-----",
        RegexOptions.None,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex SecretLike();
}
