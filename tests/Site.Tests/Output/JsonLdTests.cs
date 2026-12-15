using System.Text.Json;
using System.Xml.Linq;
using Site.Tests.Support;
using Xunit;

namespace Site.Tests.Output;

/// <summary>
/// Validates the structured data every page emits.
/// </summary>
/// <remarks>
/// The JSON-LD is assembled by Liquid, so a missing value produces a syntax error rather
/// than an empty field, and a page whose structured data does not parse is simply skipped
/// by every consumer without complaint. Since this is what search engines and answer engines
/// read to learn where the practice is and how to book it, a silent skip is expensive.
/// </remarks>
[Trait("Category", "Output")]
public sealed class JsonLdTests
{
	private static IReadOnlyList<JsonDocument> BlocksIn(string url)
		=> [.. SiteOutput.Parse(SiteOutput.FileFor(url))
			.QuerySelectorAll("script[type='application/ld+json']")
			.Select(script => JsonDocument.Parse(script.TextContent))];

	[Theory(DisplayName = "Every structured data block on the page is valid JSON with a context")]
	[MemberData(nameof(SiteOutput.AllPageUrls), MemberType = typeof(SiteOutput))]
	public void Given_a_built_page_When_parsing_its_structured_data_Then_every_block_is_valid(string url)
	{
		var blocks = BlocksIn(url);

		Assert.NotEmpty(blocks);
		Assert.All(blocks, block => Assert.True(block.RootElement.TryGetProperty("@context", out _)));
	}

	[Theory(DisplayName = "The practice node carries the address, phone and booking link a listing needs")]
	[MemberData(nameof(SiteOutput.AllPageUrls), MemberType = typeof(SiteOutput))]
	public void Given_a_built_page_When_reading_the_business_node_Then_it_is_complete(string url)
	{
		var business = BlocksIn(url)
			.Where(static block => block.RootElement.TryGetProperty("@graph", out _))
			.SelectMany(static block => block.RootElement.GetProperty("@graph").EnumerateArray())
			.Single(static node => node.GetProperty("@id").GetString()!.EndsWith("#business", StringComparison.Ordinal));

		Assert.False(string.IsNullOrWhiteSpace(business.GetProperty("telephone").GetString()));
		Assert.False(string.IsNullOrWhiteSpace(
			business.GetProperty("address").GetProperty("streetAddress").GetString()));

		var bookingUrl = business
			.GetProperty("potentialAction")
			.GetProperty("target")
			.GetProperty("urlTemplate")
			.GetString()!;

		var expectedLanguage = url.StartsWith("/en/", StringComparison.Ordinal) ? "en" : "fr";

		Assert.Contains($"/BookingWidget/{expectedLanguage}", bookingUrl, StringComparison.Ordinal);
	}

	[Fact(DisplayName = "Every published page has a single revision date matching the sitemap")]
	public void Given_published_pages_When_reading_the_sitemap_Then_revision_dates_match()
	{
		var sitemap = XDocument.Parse(SiteOutput.ReadOrNull("sitemap.xml")!);
		XNamespace ns = "http://www.sitemaps.org/schemas/sitemap/0.9";
		var dates = sitemap.Descendants(ns + "url").ToDictionary(
			entry => new Uri(entry.Element(ns + "loc")!.Value).AbsolutePath,
			entry => entry.Element(ns + "lastmod")?.Value.Split('T')[0]);

		foreach (var source in SourcePage.All().Where(page => page.Ref is not null && page.InSitemap))
		{
			var modified = source.FrontMatter["last_modified_at"]?.ToString();
			Assert.True(DateOnly.TryParseExact(modified, "yyyy-MM-dd", out _), source.RelativePath);
			Assert.Equal(modified, dates[source.Permalink!]);
		}
	}

	[Theory(DisplayName = "Signed pages agree on authorship, page type and dates across HTML and JSON-LD")]
	[MemberData(nameof(SiteOutput.IndexablePageUrls), MemberType = typeof(SiteOutput))]
	public void Given_a_signed_page_When_reading_its_metadata_Then_the_dates_and_author_agree(string url)
	{
		var source = SourcePage.All().Single(page => page.Permalink == url);
		if (!Rules.HealthPageRefs.Contains(source.Ref!) && source.Ref != "osteopathy")
		{
			return;
		}

		var document = SiteOutput.Parse(SiteOutput.FileFor(url));
		var canonical = document.QuerySelector("link[rel=canonical]")!.GetAttribute("href");
		var blocks = BlocksIn(url).Select(block => block.RootElement).ToList();
		var page = Assert.Single(blocks, block =>
			block.TryGetProperty("@type", out var type) && type.ToString() is "WebPage" or "MedicalWebPage");
		var medical = source.Ref is "chronic" or "fibromyalgia-resources";
		Assert.Equal(medical ? "MedicalWebPage" : "WebPage", page.GetProperty("@type").GetString());
		Assert.Equal(medical, page.TryGetProperty("about", out _));
		Assert.Equal(canonical, page.GetProperty("url").GetString());
		var person = Assert.Single(blocks, block =>
			block.TryGetProperty("@type", out var type) && type.ToString() == "Person");
		Assert.Equal(person.GetProperty("@id").GetString(), page.GetProperty("author").GetProperty("@id").GetString());

		var published = page.GetProperty("datePublished").GetString();
		var modified = page.GetProperty("dateModified").GetString();
		Assert.Equal(source.FrontMatter["date"]?.ToString(), published);
		Assert.Equal(source.FrontMatter["last_modified_at"]?.ToString(), modified);
		Assert.True(DateOnly.ParseExact(published!, "yyyy-MM-dd") <= DateOnly.ParseExact(modified!, "yyyy-MM-dd"));
		Assert.Equal(modified, document.QuerySelector(".byline time")?.GetAttribute("datetime"));
	}

	[Fact(DisplayName = "The about page describes the practitioner as a person, which is what an author lookup needs")]
	public void Given_the_about_pages_When_reading_their_structured_data_Then_a_person_is_described()
	{
		foreach (var url in new[] { "/a-propos/", "/en/about/" })
		{
			var person = BlocksIn(url)
				.SingleOrDefault(static block =>
					block.RootElement.TryGetProperty("@type", out var type) && type.GetString() == "Person");

			Assert.True(person is not null, $"{url} has no Person node");
			Assert.Equal("Julien Éclancher", person!.RootElement.GetProperty("name").GetString());
		}
	}

	[Theory(DisplayName = "A page's FAQ markup and its FAQ structured data describe the same questions")]
	[MemberData(nameof(SiteOutput.AllPageUrls), MemberType = typeof(SiteOutput))]
	public void Given_a_page_with_a_faq_When_comparing_markup_and_data_Then_the_counts_agree(string url)
	{
		var document = SiteOutput.Parse(SiteOutput.FileFor(url));
		var rendered = document.QuerySelectorAll(".faq-item").Length;

		var faqBlock = BlocksIn(url).SingleOrDefault(static block =>
			block.RootElement.TryGetProperty("@type", out var type) && type.GetString() == "FAQPage");

		if (rendered == 0)
		{
			Assert.Null(faqBlock);
			return;
		}

		Assert.True(faqBlock is not null, $"{url} renders {rendered} FAQ entries but emits no FAQPage data");
		Assert.Equal(rendered, faqBlock!.RootElement.GetProperty("mainEntity").GetArrayLength());
	}

	[Theory(DisplayName = "Inner pages emit a breadcrumb trail back to their language's home page")]
	[MemberData(nameof(SiteOutput.IndexablePageUrls), MemberType = typeof(SiteOutput))]
	public void Given_an_inner_page_When_reading_its_breadcrumb_Then_it_leads_home(string url)
	{
		if (url is "/" or "/en/")
		{
			return;
		}

		var breadcrumb = BlocksIn(url).SingleOrDefault(static block =>
			block.RootElement.TryGetProperty("@type", out var type) && type.GetString() == "BreadcrumbList");

		Assert.True(breadcrumb is not null, $"{url} has no breadcrumb");

		var items = breadcrumb!.RootElement.GetProperty("itemListElement").EnumerateArray().ToArray();
		var expectedHome = url.StartsWith("/en/", StringComparison.Ordinal)
			? SiteOutput.Origin + "/en/"
			: SiteOutput.Origin + "/";

		Assert.InRange(items.Length, 2, 3);
		Assert.Equal(expectedHome, items[0].GetProperty("item").GetString());
		Assert.Equal(SiteOutput.Origin + url, items[^1].GetProperty("item").GetString());

		// Positions must run 1..n without a gap, or the trail is ignored.
		for (var index = 0; index < items.Length; index++)
		{
			Assert.Equal(index + 1, items[index].GetProperty("position").GetInt32());
		}

		// A page nested under another must sit below it in the trail, not beside it.
		if (items.Length == 3)
		{
			var parent = items[1].GetProperty("item").GetString()!;

			Assert.StartsWith(parent, SiteOutput.Origin + url, StringComparison.Ordinal);
			Assert.NotEqual(parent, SiteOutput.Origin + url);
		}
	}
}
