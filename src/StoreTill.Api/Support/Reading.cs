namespace StoreTill.Api.Support;

public static class Reading
{
    /// <summary>
    /// Lets a page stop reading when the browser has gone. Not for a form that was sent in:
    /// it goes on to save, and has to see the whole page to do it.
    /// </summary>
    public static CancellationToken CancelIfGone(this HttpContext context) =>
        HttpMethods.IsGet(context.Request.Method) ? context.RequestAborted : default;
}
