using System;
using System.Globalization;
using System.Security.Principal;
using System.Text.RegularExpressions;

internal static class PowerHost
{
    private static readonly Regex RequestPattern = new Regex(
        @"\A[a-f0-9]{32}\|(GPU-[a-fA-F0-9]{8}(?:-[a-fA-F0-9]{4}){3}-[a-fA-F0-9]{12})\|(default|[0-9]{1,5})\z",
        RegexOptions.CultureInvariant);

    private static int Main(string[] args)
    {
        try
        {
            using (var identity = WindowsIdentity.GetCurrent())
            {
                if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
                    return 5;
                return args.Length == 1 ? ApplyRequest(args[0]) : 2;
            }
        }
        catch { return 1; }
    }

    private static int ApplyRequest(string request)
    {
        if (string.IsNullOrEmpty(request) || request.Length > 90) return 2;
        var match = RequestPattern.Match(request);
        if (!match.Success) return 2;
        var uuid = match.Groups[1].Value;
        var target = match.Groups[2].Value;
        int? watts = target == "default" ? (int?)null : int.Parse(target, CultureInfo.InvariantCulture);
        return NvidiaPowerPolicy.Apply(uuid, watts);
    }
}
