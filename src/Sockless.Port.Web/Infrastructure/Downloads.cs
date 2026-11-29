using System.Text;
using Microsoft.Net.Http.Headers;

namespace Sockless.Port.Web.Infrastructure;

public static class Downloads
{
    /// <summary>An attachment header that survives any file name: an ASCII fallback plus the UTF-8 name.</summary>
    public static string Attachment(string fileName)
    {
        var ascii = new StringBuilder(fileName.Length);
        foreach (var c in fileName)
            ascii.Append(c is >= ' ' and < (char)127 and not '"' and not '\\' ? c : '_');
        return new ContentDispositionHeaderValue("attachment") { FileName = ascii.ToString(), FileNameStar = fileName }.ToString();
    }
}
