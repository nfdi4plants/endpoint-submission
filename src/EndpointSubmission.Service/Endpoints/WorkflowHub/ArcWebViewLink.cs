using System.Globalization;
using System.Text.RegularExpressions;
using System.Web;

namespace EndpointSubmission.Service.Endpoints.WorkflowHub;

/// <summary>
/// The "Open in ARCWebView" line that every upload appends to the description of its WorkflowHub
/// entry, public or private, so the link is already there when a private entry is made public. The
/// link names the entry, not a version: the viewer reads the entry's versions through WorkflowHub's
/// GA4GH TRS API and opens the latest one. TRS answers cross-origin requests, so the viewer on
/// GitHub Pages can load the crate in the browser. It can only load public entries.
/// </summary>
public static class ArcWebViewLink
{
    public const string ViewerUrl = "https://nfdi4plants.github.io/ARCWebView/";

    /// <summary>The viewer reads from this host when the link names none.</summary>
    public const string DefaultHost = "workflowhub.eu";

    /// <summary>
    /// A viewer address with a query, up to the first character that ends a link in markdown or text,
    /// or the start of a fragment.
    /// </summary>
    private static readonly Regex ViewerLinks = new(
        @"https?://nfdi4plants\.github\.io/ARCWebView/?\?(?<query>[^\s()\[\]<>""'#]*)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    /// <summary>The viewer link for an entry. Any instance other than the default host is named in the link.</summary>
    public static string For(string baseUrl, int workflowId)
    {
        var link = ViewerUrl + "?workflowhub=" + workflowId.ToString(CultureInfo.InvariantCulture);
        var host = new Uri(baseUrl).Host;
        return string.Equals(host, DefaultHost, StringComparison.OrdinalIgnoreCase)
            ? link
            : link + "&host=" + Uri.EscapeDataString(host);
    }

    /// <summary>
    /// The entry's description with the link line appended, or null when the description already
    /// holds a viewer link that opens this entry. The existing text stays as it is. An entry without
    /// a description gets the link line alone.
    /// </summary>
    public static string? AppendTo(string? description, string baseUrl, int workflowId)
    {
        if (HasLink(description, baseUrl, workflowId)) return null;

        var line = $"[Open in ARCWebView]({For(baseUrl, workflowId)})";
        return string.IsNullOrWhiteSpace(description) ? line : description.TrimEnd() + "\n\n" + line;
    }

    /// <summary>
    /// Whether the text holds a viewer link that opens this entry on this instance, in whatever
    /// parameter order and whether or not it names the default host.
    /// </summary>
    internal static bool HasLink(string? text, string baseUrl, int workflowId)
    {
        if (string.IsNullOrEmpty(text)) return false;

        var id = workflowId.ToString(CultureInfo.InvariantCulture);
        var instanceHost = new Uri(baseUrl).Host;
        foreach (Match match in ViewerLinks.Matches(text))
        {
            var query = HttpUtility.ParseQueryString(match.Groups["query"].Value.Replace("&amp;", "&"));
            var host = query["host"] ?? DefaultHost;
            if (query["workflowhub"] == id && string.Equals(host, instanceHost, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }
}
