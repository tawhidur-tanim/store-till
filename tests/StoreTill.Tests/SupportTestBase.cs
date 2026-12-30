using System.Net;
using System.Text.RegularExpressions;

namespace StoreTill.Tests;

// Signing in to the support pages and sending their forms.
public abstract partial class SupportTestBase(SqlServer sql)
{
    protected SqlServer Sql { get; } = sql;
    protected static CancellationToken Cancel => TestContext.Current.CancellationToken;

    protected static async Task<HttpResponseMessage> SendFormAsync(HttpClient browser, string page, string form, params (string Name, string Value)[] fields)
    {
        var html = await browser.GetStringAsync(page, Cancel);
        var token = Token().Match(html).Groups[1].Value;
        return await browser.PostAsync(page, new FormUrlEncodedContent(
            fields.Append(("_handler", form)).Append(("__RequestVerificationToken", token)).Select(f => KeyValuePair.Create(f.Item1, f.Item2))), Cancel);
    }

    protected async Task<HttpClient> SignInAsync(string role)
    {
        var name = $"{role}{Guid.NewGuid():N}";
        var browser = Sql.Browser();
        var answer = await SendFormAsync(browser, "/support/login", "sign-in", ("Form.Name", name), ("Form.Password", await Sql.AddAccountAsync(name, role)));
        Assert.Equal(HttpStatusCode.Redirect, answer.StatusCode);
        return browser;
    }

    [GeneratedRegex("name=\"__RequestVerificationToken\" value=\"([^\"]+)\"")]
    private static partial Regex Token();
}
