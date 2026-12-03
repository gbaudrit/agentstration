using System.Net;
using Agentstration.Workplace.Client;
using Microsoft.Extensions.Localization;

namespace Agentstration.Workplace.Web.Components.Pages;

public static class WorkplaceWorkPresentation
{
    public static string Error(Exception error, IStringLocalizer<WorkplacePageStrings> labels)
    {
        if (error is HttpRequestException { StatusCode: HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized }) return labels["Projects.Denied"];
        if (error is HttpRequestException { StatusCode: HttpStatusCode.NotFound }) return labels["Projects.NotFound"];
        if (error is WorkplaceApiException request && !labels["WorkError." + request.Code].ResourceNotFound) return labels["WorkError." + request.Code];
        if (error is HttpRequestException { StatusCode: HttpStatusCode.Conflict or HttpStatusCode.PreconditionFailed }) return labels["Projects.Conflict"];
        return error is WorkplaceApiException requestFailure ? labels["Projects.RequestFailedWithCode", requestFailure.Code] : labels["Projects.RequestFailed"];
    }
    public static string Diagnostic(string? code, IStringLocalizer<WorkplacePageStrings> labels) =>
        code is not null && !labels["WorkError." + code].ResourceNotFound ? labels["WorkError." + code] : labels["Projects.Unavailable"];
}
