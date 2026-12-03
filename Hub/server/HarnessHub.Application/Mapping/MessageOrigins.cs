using HarnessHub.Domain;

namespace HarnessHub.Application.Mapping;

internal static class MessageOrigins
{
    public static string? Of(Message message) => message.AuthorKind;
}
