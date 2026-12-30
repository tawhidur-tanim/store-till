namespace StoreTill.Api.Support;

public static class Requests
{
    // A sent form has to save, so only a GET is cancelled.
    public static CancellationToken CancelIfGone(this HttpContext context) =>
        HttpMethods.IsGet(context.Request.Method) ? context.RequestAborted : default;
}
