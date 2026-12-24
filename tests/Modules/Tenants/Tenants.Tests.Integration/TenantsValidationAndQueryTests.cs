using System.Net;
using System.Net.Http.Json;
using AlphaZero.Modules.Tenants.Application.Queries;
using AlphaZero.Modules.Tenants.Domain;
using AlphaZero.Modules.Tenants.Presentation.Endpoints.CreateTenant;
using AlphaZero.Modules.Tenants.Presentation.Endpoints.LookupTenant;
using AlphaZero.Modules.Tenants.Tests.Integration.Abstractions;
using AlphaZero.Shared.Queries;

namespace AlphaZero.Modules.Tenants.Tests.Integration;

[Collection("TenantsApi")]
public class TenantsValidationAndQueryTests(TenantsApiFactory factory)
{
    private static string UniqueSubdomain(string prefix) =>
        $"{prefix}-{Guid.NewGuid():N}"[..24].ToLowerInvariant();

    [Fact]
    public async Task CreateTenant_WhenOptionalBrandingUrlsOmitted_Returns201()
    {
        using var client = factory.CreateClient();
        var subdomain = UniqueSubdomain("omit");

        var response = await client.PostAsJsonAsync("/tenants", new
        {
            name = "Omitted URLs Academy",
            subdomain
        });

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var created = await response.Content.ReadFromJsonAsync<CreateTenantResponse>();
        created.Should().NotBeNull();

        var dto = await client.GetFromJsonAsync<TenantDto>($"/tenants/{created!.Id}");
        dto.Should().NotBeNull();
        dto!.PrimaryColor.Should().Be(TenantBranding.DefaultPrimaryColor);
        dto.SecondaryColor.Should().BeNull();
        dto.LogoUrl.Should().BeNull();
        dto.DarkModeLogoUrl.Should().BeNull();
        dto.FaviconUrl.Should().BeNull();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task CreateTenant_WhenOptionalBrandingUrlsNullOrEmpty_Returns201(string? urlValue)
    {
        using var client = factory.CreateClient();
        var subdomain = UniqueSubdomain("empty");

        var response = await client.PostAsJsonAsync("/tenants", new
        {
            name = "Empty URLs Academy",
            subdomain,
            logoUrl = urlValue,
            darkModeLogoUrl = urlValue,
            faviconUrl = urlValue
        });

        response.StatusCode.Should().Be(HttpStatusCode.Created);
    }

    [Theory]
    [InlineData("logoUrl", "ftp://example.com/logo.png")]
    [InlineData("logoUrl", "/relative/logo.png")]
    [InlineData("logoUrl", "not-a-url")]
    [InlineData("darkModeLogoUrl", "javascript:alert(1)")]
    [InlineData("faviconUrl", "relative/favicon.ico")]
    public async Task CreateTenant_WhenBrandingUrlInvalid_Returns400(string field, string value)
    {
        using var client = factory.CreateClient();
        var payload = new Dictionary<string, object?>
        {
            ["name"] = "Bad URL Academy",
            ["subdomain"] = UniqueSubdomain("badurl"),
            [field] = value
        };

        var response = await client.PostAsJsonAsync("/tenants", payload);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task CreateTenant_WhenBrandingUrlExceeds512Chars_Returns400()
    {
        using var client = factory.CreateClient();
        var tooLongUrl = "https://example.com/" + new string('a', 500);

        var response = await client.PostAsJsonAsync("/tenants", new
        {
            name = "Long URL Academy",
            subdomain = UniqueSubdomain("longurl"),
            logoUrl = tooLongUrl
        });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Theory]
    [InlineData("-leading")]
    [InlineData("trailing-")]
    [InlineData("-both-")]
    [InlineData("under_score")]
    [InlineData("has.dot")]
    [InlineData("has space")]
    [InlineData("")]
    public async Task CreateTenant_WhenSubdomainInvalid_Returns400(string badSubdomain)
    {
        using var client = factory.CreateClient();

        var response = await client.PostAsJsonAsync("/tenants", new
        {
            name = "Bad Subdomain Academy",
            subdomain = badSubdomain
        });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task CreateTenant_WhenSubdomainExceeds64Chars_Returns400()
    {
        using var client = factory.CreateClient();

        var response = await client.PostAsJsonAsync("/tenants", new
        {
            name = "Long Subdomain Academy",
            subdomain = new string('a', 65)
        });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Theory]
    [InlineData("primaryColor", "2563eb")]
    [InlineData("primaryColor", "#12345")]
    [InlineData("secondaryColor", "#ZZZZZZ")]
    public async Task CreateTenant_WhenHexColorInvalid_Returns400(string field, string badColor)
    {
        using var client = factory.CreateClient();
        var payload = new Dictionary<string, object?>
        {
            ["name"] = "Bad Color Academy",
            ["subdomain"] = UniqueSubdomain("badcol"),
            [field] = badColor
        };

        var response = await client.PostAsJsonAsync("/tenants", payload);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task CreateAndLookup_NormalizeMixedCaseSubdomainToLowercase()
    {
        using var client = factory.CreateClient();
        var baseSub = UniqueSubdomain("mix");
        var mixedSub = baseSub.ToUpperInvariant();

        var createResponse = await client.PostAsJsonAsync("/tenants", new
        {
            name = "Mixed Case Academy",
            subdomain = mixedSub
        });

        createResponse.StatusCode.Should().Be(HttpStatusCode.Created);
        var created = await createResponse.Content.ReadFromJsonAsync<CreateTenantResponse>();

        using var lookupRequest = new HttpRequestMessage(HttpMethod.Get, $"/tenants/lookup?subdomain={mixedSub}");
        lookupRequest.Headers.Add("X-Test-Anonymous", "true");
        var lookupResponse = await client.SendAsync(lookupRequest);

        lookupResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var lookup = await lookupResponse.Content.ReadFromJsonAsync<LookupTenantResponse>();
        lookup.Should().NotBeNull();
        lookup!.Id.Should().Be(created!.Id);
        lookup.Subdomain.Should().Be(baseSub);
    }

    [Theory]
    [InlineData("/tenants/lookup")]
    [InlineData("/tenants/lookup?subdomain=")]
    [InlineData("/tenants/lookup?subdomain=%20%20")]
    public async Task LookupTenant_WhenSubdomainMissingOrWhitespace_Returns400(string url)
    {
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Add("X-Test-Anonymous", "true");

        var response = await client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Theory]
    [InlineData("/tenants?page=0")]
    [InlineData("/tenants?page=-1")]
    [InlineData("/tenants?perPage=0")]
    [InlineData("/tenants?perPage=101")]
    public async Task ListTenants_WhenPaginationInvalid_Returns400(string url)
    {
        using var client = factory.CreateClient();

        var response = await client.GetAsync(url);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task ListTenants_WhenSearchExceedsMaxLength_Returns400()
    {
        using var client = factory.CreateClient();
        var tooLong = new string('s', 257);

        var response = await client.GetAsync($"/tenants?q={tooLong}");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task ListTenants_FiltersNameAndSubdomainCaseInsensitively()
    {
        using var client = factory.CreateClient();
        var token = Guid.NewGuid().ToString("N")[..10];
        var subdomain = $"ilike-{token}".ToLowerInvariant();
        var name = $"Quantum Physics {token}";

        var createResponse = await client.PostAsJsonAsync("/tenants", new { name, subdomain });
        createResponse.StatusCode.Should().Be(HttpStatusCode.Created);
        var created = await createResponse.Content.ReadFromJsonAsync<CreateTenantResponse>();

        // Search by uppercased name fragment
        var byName = await client.GetFromJsonAsync<PagedResult<TenantDto>>($"/tenants?q={Uri.EscapeDataString($"QUANTUM PHYSICS {token.ToUpperInvariant()}")}");
        byName.Should().NotBeNull();
        byName!.Items.Should().Contain(t => t.Id == created!.Id);

        // Search by uppercased subdomain fragment
        var bySub = await client.GetFromJsonAsync<PagedResult<TenantDto>>($"/tenants?q={Uri.EscapeDataString(subdomain.ToUpperInvariant())}");
        bySub.Should().NotBeNull();
        bySub!.Items.Should().Contain(t => t.Id == created!.Id);
    }

    [Fact]
    public async Task UpdateTenant_PerformsFullReplacement_ClearingOptionalFieldsAndResettingPrimaryColor()
    {
        using var client = factory.CreateClient();
        var subdomain = UniqueSubdomain("repl");

        var createResponse = await client.PostAsJsonAsync("/tenants", new
        {
            name = "Full Replace Academy",
            subdomain,
            primaryColor = "#1E3A8A",
            secondaryColor = "#F59E0B",
            logoUrl = "https://cdn.example.com/logo.png",
            darkModeLogoUrl = "https://cdn.example.com/dark.png",
            faviconUrl = "https://cdn.example.com/favicon.ico"
        });
        createResponse.StatusCode.Should().Be(HttpStatusCode.Created);
        var created = await createResponse.Content.ReadFromJsonAsync<CreateTenantResponse>();

        var updateResponse = await client.PutAsJsonAsync($"/tenants/{created!.Id}", new
        {
            name = "Replaced Academy",
            primaryColor = (string?)null,
            secondaryColor = (string?)null,
            logoUrl = (string?)null,
            darkModeLogoUrl = (string?)null,
            faviconUrl = (string?)null
        });
        updateResponse.StatusCode.Should().Be(HttpStatusCode.NoContent);

        var dto = await client.GetFromJsonAsync<TenantDto>($"/tenants/{created.Id}");
        dto.Should().NotBeNull();
        dto!.Name.Should().Be("Replaced Academy");
        dto.PrimaryColor.Should().Be(TenantBranding.DefaultPrimaryColor);
        dto.SecondaryColor.Should().BeNull();
        dto.LogoUrl.Should().BeNull();
        dto.DarkModeLogoUrl.Should().BeNull();
        dto.FaviconUrl.Should().BeNull();
    }

    [Fact]
    public async Task UpdateTenant_WhenBrandingUrlInvalid_Returns400()
    {
        using var client = factory.CreateClient();
        var subdomain = UniqueSubdomain("updurl");
        var createResponse = await client.PostAsJsonAsync("/tenants", new
        {
            name = "Update Validation Academy",
            subdomain
        });
        createResponse.StatusCode.Should().Be(HttpStatusCode.Created);
        var created = await createResponse.Content.ReadFromJsonAsync<CreateTenantResponse>();

        var updateResponse = await client.PutAsJsonAsync($"/tenants/{created!.Id}", new
        {
            name = "Update Validation Academy",
            logoUrl = "not-a-valid-url"
        });

        updateResponse.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Theory]
    [InlineData("alphazero")]
    [InlineData("API")]
    [InlineData("www")]
    [InlineData("  admin  ")]
    public async Task CreateTenant_WhenSubdomainReserved_Returns400WithSubdomainReservedError(string reservedSubdomain)
    {
        using var client = factory.CreateClient();

        var response = await client.PostAsJsonAsync("/tenants", new
        {
            name = "Reserved Subdomain Academy",
            subdomain = reservedSubdomain
        });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var body = await response.Content.ReadAsStringAsync();
        body.Should().Contain(ReservedSubdomains.ErrorCode);
    }

    [Fact]
    public async Task CreateTenant_WhenSubdomainIsUnreservedCompoundOfReservedLabel_Returns201()
    {
        using var client = factory.CreateClient();

        var response = await client.PostAsJsonAsync("/tenants", new
        {
            name = "API School Academy",
            subdomain = UniqueSubdomain("api-school")
        });

        response.StatusCode.Should().Be(HttpStatusCode.Created);
    }

    [Fact]
    public async Task LookupTenant_WhenSubdomainIsAlphazero_Returns200()
    {
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/tenants/lookup?subdomain=alphazero");
        request.Headers.Add("X-Test-Anonymous", "true");

        var response = await client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var lookup = await response.Content.ReadFromJsonAsync<LookupTenantResponse>();
        lookup.Should().NotBeNull();
        lookup!.Subdomain.Should().Be("alphazero");
    }
}
