namespace BioImager;

internal static class OmeZarrUriResolver
{
    // IDR publishes these same objects at livingobjects.ebi.ac.uk. Its
    // s3://idr endpoint is not reachable on every network, while the public
    // HTTPS URL also works with ZarrNET's HTTP store.
    internal static string Resolve(string source)
    {
        string value = source.Trim();
        if (Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
            uri.Scheme.Equals("s3", StringComparison.OrdinalIgnoreCase) &&
            uri.Host.Equals("idr", StringComparison.OrdinalIgnoreCase))
        {
            return "https://livingobjects.ebi.ac.uk/idr/" + uri.AbsolutePath.TrimStart('/') + uri.Query;
        }
        return value;
    }
}
