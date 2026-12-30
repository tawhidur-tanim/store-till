using System.Net;
using System.Text.RegularExpressions;

namespace StoreTill.Tests;

public static class Html
{
    // The page as read: characters decoded, and no line breaks or spaces between tags.
    public static string Clean(string html) => Regex.Replace(Regex.Replace(WebUtility.HtmlDecode(html), @"\s+", " "), "> <", "><");
}
