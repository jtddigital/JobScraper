using System.Net.Http.Headers;
using System.Text;
using JobScraper.Scraping;

namespace JobScraper.Tests;

public class HttpTextTests
{
    private static HttpContent Json(string body, string charset)
    {
        var c = new ByteArrayContent(Encoding.UTF8.GetBytes(body));
        c.Headers.TryAddWithoutValidation("Content-Type", $"application/json; charset={charset}");
        return c;
    }

    [Theory]
    [InlineData("utf8")]          // a common misspelling
    [InlineData("\"UTF-8\"")]
    [InlineData("x-unknown-set")] // not a character set at all
    public async Task Reads_text_whatever_the_character_set_label_says(string charset)
    {
        const string body = "{\"title\":\"Qualitätsingenieur – Zürich\"}";
        Assert.Equal(body, await HttpText.ReadAsync(Json(body, charset)));
    }

    [Fact]
    public async Task Where_dotnet_itself_gives_up()
    {
        // The error JobScraper hit on Adzuna's answers.
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => Json("{}", "x-unknown-set").ReadAsStringAsync());
        Assert.Contains("character set", ex.Message);
        Assert.Equal("{}", await HttpText.ReadAsync(Json("{}", "x-unknown-set")));
    }

    [Fact]
    public void A_byte_order_mark_wins_and_latin1_labels_still_work()
    {
        Assert.Equal("abc", HttpText.Decode([0xEF, 0xBB, 0xBF, (byte)'a', (byte)'b', (byte)'c'], "iso-8859-1"));
        Assert.Equal("café", HttpText.Decode(Encoding.Latin1.GetBytes("café"), "iso-8859-1"));
    }
}
