using System;
using System.IO;
using Jellyfin.Plugin.Babelfin.Settings;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Babelfin.Api;

/// <summary>Reports validation problems, storage conflicts and temporary library failures without exposing server paths.</summary>
[AttributeUsage(AttributeTargets.Class)]
public sealed class StorageApiErrorsAttribute : ExceptionFilterAttribute
{
    /// <inheritdoc />
    public override void OnException(ExceptionContext context)
    {
        if (context.Exception is SettingsConflictException fields)
        {
            context.Result = new ObjectResult(fields.Problem) { StatusCode = StatusCodes.Status409Conflict };
            context.ExceptionHandled = true;
            return;
        }
        if (context.Exception is LibraryUnavailableException unavailable)
        {
            if (context.HttpContext.RequestServices?.GetService(typeof(ILogger<StorageApiErrorsAttribute>)) is ILogger<StorageApiErrorsAttribute> libraryLogger)
                libraryLogger.LogWarning(unavailable, "[Babelfin] Library API read failed; returning temporary unavailability with retry guidance");
            context.Result = new ObjectResult(new ApiProblem(unavailable.Message, Array.Empty<ValidationError>()) { Code = "library-unavailable" }) { StatusCode = StatusCodes.Status503ServiceUnavailable };
            context.ExceptionHandled = true;
            return;
        }
        if (context.Exception is SettingsValidationException invalid)
        {
            context.Result = new BadRequestObjectResult(invalid.Problem);
            context.ExceptionHandled = true;
            return;
        }
        if (context.Exception is BadHttpRequestException badRequest)
        {
            // The web server's own refusal (a body over the route's size limit is 413) keeps its status: it derives from IOException but is no storage failure.
            var tooLarge = badRequest.StatusCode == StatusCodes.Status413PayloadTooLarge;
            context.Result = new ObjectResult(new ApiProblem(tooLarge ? "The request is too large." : "The request could not be read.", Array.Empty<ValidationError>())
            { Code = tooLarge ? "request-too-large" : "request-failed" })
            { StatusCode = badRequest.StatusCode };
            context.ExceptionHandled = true;
            return;
        }
        if (context.Exception is not (IOException or UnauthorizedAccessException)) return;
        if (context.Exception is not PersonStorageConflictException
            && context.HttpContext.RequestServices?.GetService(typeof(ILogger<StorageApiErrorsAttribute>)) is ILogger<StorageApiErrorsAttribute> logger)
            logger.LogError(context.Exception, "[Babelfin] Storage API request failed; returning a conflict without changing the preserved settings");
        var message = context.Exception is PersonStorageConflictException conflict ? conflict.Message
            : "The settings could not be read or saved. Check server storage availability and permissions, then retry. The server log has the details.";
        context.Result = new ObjectResult(new ApiProblem(message, Array.Empty<ValidationError>()) { Code = context.Exception is PersonStorageConflictException storage ? storage.Code : "storage-unavailable" }) { StatusCode = StatusCodes.Status409Conflict };
        context.ExceptionHandled = true;
    }
}
