using System.Text.Json;
using MessageBridge.Admin;
using MessageBridge.Application.Templates;
using MessageBridge.Infrastructure.Catalog;
using MessageBridge.IntegrationTests.Fixtures;
using MessageBridge.IntegrationTests.Persistence;
using Microsoft.AspNetCore.Http;
using Shouldly;

namespace MessageBridge.IntegrationTests;

[Collection(IntegrationTestCollection.Name)]
public sealed class TemplateListingTests(IntegrationEnvironmentFixture fixture)
{
    [Fact]
    public async Task Postgres_groups_filters_and_pages_before_materializing_template_rows()
    {
        await using var scenario = await MigratedDatabaseScenario.CreateAsync(fixture);
        var db = scenario.DbContext;
        var settings = new CatalogSettings();
        foreach (var (key, number, name) in new[]
        {
            ("target", 1, "Old title"), ("target", 2, "Current title"), ("other", 1, "Other title")
        })
        {
            db.Add(new Revision
            {
                Scope = settings.Scope,
                Key = key,
                Locale = "en-US",
                Variant = "Text",
                Number = number,
                Draft = new Draft(key, name, "Test", "en-US", "Text", "", "Body", "", false, [], [], [], [])
            });
        }
        await db.SaveChangesAsync();
        var repo = new TemplateCatalog(db, settings);
        var response = await TemplateListing.ReadAsync(
            new Filters("target", "en-US", "Text", null, null, null, null),
            repo, settings, new DefaultHttpContext());
        var json = JsonSerializer.SerializeToElement(response);
        var rows = json.GetProperty("Rows");
        rows.GetArrayLength().ShouldBe(1);
        rows[0].GetProperty("Name").GetString().ShouldBe("Current title");
        rows[0].GetProperty("Number").GetInt32().ShouldBe(2);
    }
}
