using System.Reflection;

namespace JsonInsight.Platform;

/// <summary>
/// What build this is, as one string both front ends show in the same place.
///
/// <para>
/// It is <c>MAJOR.MINOR.COMMITS</c>. Only the first two numbers are written down, in
/// Directory.Build.props; the third is the number of git commits, read at build time — see the note
/// there — and the whole is stamped onto every assembly in the solution as
/// <see cref="AssemblyInformationalVersionAttribute"/>. This class is the only thing that reads it
/// back, so "what version is this" has one answer rather than one per window.
/// </para>
///
/// <para>
/// It reads the version off <em>this</em> assembly rather than off <c>GetEntryAssembly()</c>, for two
/// reasons. The entry assembly differs between the front ends (JsonInsight.exe and
/// WebJsonInsight.exe) and is null outright under some hosts and test runners, so the obvious call is
/// the one that returns nothing exactly when a screenshot of the version would be most useful. And
/// every project in the solution is versioned together by Directory.Build.props, so this assembly's
/// number is the same number the executable in front of it carries — by construction, not by luck.
/// </para>
/// </summary>
public static class AppVersion
{
    /// <summary>
    /// The full informational version, e.g. <c>1.0.25</c> for the build of the twenty-fifth commit.
    /// Falls back to <c>0.0.0-unknown</c> if the attribute is somehow missing, which
    /// is a build that was assembled by something other than this solution's build.
    /// </summary>
    public static string Full { get; } = Read();

    /// <summary>
    /// What goes in the header: <see cref="Full"/> with a <c>v</c> in front and any <c>+metadata</c>
    /// suffix dropped. The build is told not to append one, so this is a guard for a build made some
    /// other way: a commit hash is forty characters of noise beside a title.
    /// </summary>
    public static string Display { get; } = "v" + Trim(Full);

    /// <summary>
    /// The tooltip behind <see cref="Display"/>. Says what the last number means, because it is the
    /// part that tells two builds apart.
    /// </summary>
    public static string Tooltip { get; } =
        $"JsonInsight {Full}. The last number is the count of commits this build was made from, " +
        "so it goes up with every commit and the same commit always builds as the same version.";

    private static string Read() =>
        typeof(AppVersion).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        is { Length: > 0 } version
            ? version
            : "0.0.0-unknown";

    /// <summary>Everything up to the first <c>+</c>, which is where SemVer build metadata starts.</summary>
    private static string Trim(string version) =>
        version.IndexOf('+') is var plus && plus >= 0 ? version[..plus] : version;
}
