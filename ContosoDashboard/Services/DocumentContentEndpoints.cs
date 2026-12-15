using System.Security.Claims;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace ContosoDashboard.Services;

public static class DocumentContentEndpoints
{
    public static void MapDocumentContentEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/documents/{documentId:int}/status", async (
            int documentId,
            ClaimsPrincipal principal,
            DocumentContentService contentService,
            CancellationToken cancellationToken) =>
        {
            if (documentId <= 0)
            {
                return Results.NotFound();
            }

            var status = await contentService.GetScanStatusAsync(principal, documentId, cancellationToken);
            return status is null ? Results.NotFound() : Results.Ok(status);
        }).RequireAuthorization();

        endpoints.MapGet("/api/documents/{documentId:int}/download", async (
            int documentId,
            ClaimsPrincipal principal,
            HttpContext httpContext,
            DocumentContentService contentService,
            CancellationToken cancellationToken) =>
            await WriteDocumentResponseAsync(
                documentId, principal, httpContext, contentService, preview: false, cancellationToken))
            .RequireAuthorization();

        endpoints.MapGet("/api/documents/{documentId:int}/preview", async (
            int documentId,
            ClaimsPrincipal principal,
            HttpContext httpContext,
            DocumentContentService contentService,
            CancellationToken cancellationToken) =>
            await WriteDocumentResponseAsync(
                documentId, principal, httpContext, contentService, preview: true, cancellationToken))
            .RequireAuthorization();
    }

    public static async Task<IResult> WriteDocumentResponseAsync(
        int documentId,
        ClaimsPrincipal principal,
        HttpContext httpContext,
        DocumentContentService contentService,
        bool preview,
        CancellationToken cancellationToken = default)
    {
        if (documentId <= 0)
        {
            return Results.NotFound();
        }

        var document = await contentService.OpenAsync(principal, documentId, preview, cancellationToken);
        if (!document.Found ||
            document.Content is null ||
            document.ContentType is null ||
            document.FileName is null)
        {
            return Results.NotFound();
        }

        var disposition = new Microsoft.Net.Http.Headers.ContentDispositionHeaderValue(
            document.Inline ? "inline" : "attachment")
        {
            FileNameStar = document.FileName
        };
        httpContext.Response.Headers["Content-Disposition"] = disposition.ToString();
        httpContext.Response.Headers["X-Content-Type-Options"] = "nosniff";
        httpContext.Response.Headers["Cache-Control"] = "private, no-store";
        return Results.Stream(document.Content, document.ContentType);
    }
}
