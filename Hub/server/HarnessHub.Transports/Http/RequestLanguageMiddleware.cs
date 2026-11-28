using HarnessHub.Application.Localization;
using HarnessHub.Contracts.Localization;
using Microsoft.AspNetCore.Http;

namespace HarnessHub.Transports.Http;

internal sealed class RequestLanguageMiddleware(RequestDelegate next)
{
    public async Task InvokeAsync(HttpContext context)
    {
        var language = HarnessLanguage.ParseAcceptLanguage(context.Request.Headers.AcceptLanguage.ToString());
        using var _ = RequestLanguageContext.BeginScope(language);
        await next(context);
    }
}
