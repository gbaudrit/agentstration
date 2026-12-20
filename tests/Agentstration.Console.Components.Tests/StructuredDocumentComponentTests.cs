using Agentstration.Storage.Contracts;
using Agentstration.Web.Components.Pages;
using Agentstration.Web.Console;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Web.Tests;

[TestClass]
[DoNotParallelize]
public sealed class StructuredDocumentComponentTests
{
    [TestMethod]
    [DataRow("en-US", "Enter a display name for the Storage and each collection", "storage_metadata_invalid", 422)]
    [DataRow("en-US", "The storage connection timed out", "storage_documents_sample.deadline", 504)]
    [DataRow("en-US", "The storage backend is unavailable", "storage_documents_sample.busy", 503)]
    [DataRow("fr-FR", "Renseignez le nom d’affichage du stockage et de chaque collection", "storage_metadata_invalid", 422)]
    [DataRow("fr-FR", "La connexion au stockage a expiré", "storage_documents_sample.deadline", 504)]
    [DataRow("fr-FR", "Le stockage est indisponible", "storage_documents_sample.busy", 503)]
    public void StorageFailureHasAnActionableLocalizedError(string culture, string message, string code, int status)
    {
        using var currentCulture = new TestCultureScope(culture);
        using var context = new BunitContext();
        context.Services.AddLocalization(o => o.ResourcesPath = "Resources");
        var error = new AgentstrationApiException("PRIVATE", "fixture-error", (System.Net.HttpStatusCode)status,
            code);
        var page = context.Render<StorageError>(p => p.Add(c => c.Error, error));
        Assert.Contains(message, page.Markup);
        Assert.DoesNotContain("PRIVATE", page.Markup);
        Assert.DoesNotContain("Error.RefreshHelp", page.Markup);
    }

    [TestMethod]
    [DataRow("en-US", "A collection schema is invalid", "Only bounded, nonrecursive local references")]
    [DataRow("fr-FR", "Le schéma d’une collection est invalide", "Seules les références locales bornées et non récursives")]
    public void CollectionSchemaFailureIdentifiesTheFieldAndActionWithoutRefreshAdvice(string culture, string title, string action)
    {
        using var currentCulture = new TestCultureScope(culture);
        using var context = new BunitContext();
        context.Services.AddLocalization(o => o.ResourcesPath = "Resources");
        var error = new AgentstrationApiException("hidden diagnostic", "fixture-error", System.Net.HttpStatusCode.UnprocessableEntity,
            "storage_collection_schema_invalid")
        { ValidationIssues = [new("/definition/collections/0/schema/$defs/item/$ref", "unsupported_schema", "$ref")] };
        var page = context.Render<StorageError>(p => p.Add(c => c.Error, error));
        Assert.Contains(title, page.Markup);
        Assert.Contains(action, page.Markup);
        Assert.Contains("/definition/collections/0/schema/$defs/item/$ref", page.Markup);
        Assert.DoesNotContain("hidden diagnostic", page.Markup);
        Assert.DoesNotContain("Error.RefreshHelp", page.Markup);
    }

}
