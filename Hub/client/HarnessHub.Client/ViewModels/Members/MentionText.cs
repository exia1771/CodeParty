using System.Collections;
using HarnessHub.Contracts.Queries;

namespace HarnessHub.Client.ViewModels.Members;

/// <summary>
/// Finds "@名字" mentions by matching whole friend names, longest first, so a name with spaces
/// ("@Quick Start Reviewer") is one mention. The same rule decides what the service is told
/// (GroupViewModel.ResolveMentions looks for "@名字" too), so a highlight means a real mention.
/// </summary>
public static class MentionText
{
    public static IReadOnlyList<string> NamesOf(IEnumerable? members) =>
        (members ?? Array.Empty<object>())
            .OfType<MemberViewModel>()
            .Where(member => member.AgentId is not null && member.Name.Length > 0)
            .Select(member => member.Name)
            .Distinct(StringComparer.Ordinal)
            .OrderByDescending(name => name.Length)
            .ToList();

    /// <summary>
    /// The name friends use for the user in “@名字” (2026-11-07 user: “我看好友不知道怎么@我，给设置加个新东西，怎么让好友称呼我”):
    /// the call name set in 全部设置 → 我, else “用户” (what friends are told to write when none is set).
    /// </summary>
    public static string SelfName(string? callName) => SelfMention.Name(callName);

    /// <summary>Whether <paramref name="text"/> mentions the user by the same whole-name rule as friends' mentions.</summary>
    public static bool MentionsSelf(string? text, string? callName) =>
        SelfMention.Matches(text, callName);

    /// <summary>
    /// Mention spans in <paramref name="text"/> (start of "@", length including "@").
    /// With <paramref name="fallback"/>, an "@" followed by an unknown word still counts up to the
    /// first space, for friends who have left the group.
    /// </summary>
    public static IEnumerable<(int Start, int Length)> Find(string text, IReadOnlyList<string> names, bool fallback) =>
        Find(text, names, fallback, ignoreQuotedLines: true);

    public static IEnumerable<(int Start, int Length)> Find(string text, IReadOnlyList<string> names, bool fallback, bool ignoreQuotedLines)
    {
        var index = 0;
        while (index < text.Length)
        {
            var at = text.IndexOf('@', index);
            if (at < 0)
            {
                yield break;
            }

            // "@" must start a word and cannot be on a quoted line, so e-mails and quotes are not mentions.
            if (!SelfMention.CanStartAt(text, at) || (ignoreQuotedLines && SelfMention.IsQuotedLineAt(text, at)))
            {
                index = at + 1;
                continue;
            }

            var name = names.FirstOrDefault(candidate =>
                at + 1 + candidate.Length <= text.Length &&
                string.CompareOrdinal(text, at + 1, candidate, 0, candidate.Length) == 0);
            if (name is not null)
            {
                yield return (at, name.Length + 1);
                index = at + 1 + name.Length;
                continue;
            }

            if (fallback)
            {
                var end = at + 1;
                while (end < text.Length && (char.IsLetterOrDigit(text[end]) || text[end] is '_' or '-'))
                {
                    end++;
                }

                if (end > at + 1)
                {
                    yield return (at, end - at);
                    index = end;
                    continue;
                }
            }

            index = at + 1;
        }
    }
}
