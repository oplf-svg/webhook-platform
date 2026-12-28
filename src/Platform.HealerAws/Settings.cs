using System.Globalization;
using System.Text.RegularExpressions;

namespace Platform.HealerAws;

/// <summary>
/// The healer's settings, from the function's environment. Everything it may touch has a name that begins with "arena-": a wrong
/// setting can then not point it at the receiver of the site. Its rights on AWS say the same.
/// </summary>
public sealed partial record Settings(string Function, string Alias, Uri Address, string Records, string Copy, string Moments, int Copies, TimeSpan Length, string Region)
{
    static readonly string[] Tables = ["ARENA_RECORDS", "ARENA_COPY", "ARENA_MOMENTS"];

    public static Settings Read(Func<string, string?> setting)
    {
        var address = Checked(setting, "ARENA_ADDRESS", AddressForm(), "the address of a function in London, https://...lambda-url.eu-west-2.on.aws, without a path");
        var names = Tables.Select(name => Checked(setting, name, ArenaForm(), "a name that begins with arena-")).ToArray();
        if (names.Distinct(StringComparer.Ordinal).Count() != names.Length)
            throw new InvalidOperationException("ARENA_RECORDS, ARENA_COPY and ARENA_MOMENTS have to be three different tables.");
        return new Settings(
            Checked(setting, "ARENA_FUNCTION", ArenaForm(), "a name that begins with arena-"),
            Checked(setting, "ARENA_ALIAS", AliasForm(), "small letters"),
            new Uri(address), names[0], names[1], names[2],
            Number(setting, "ARENA_COPIES", 1, 10),
            TimeSpan.FromSeconds(Number(setting, "ARENA_SECONDS", 10, 600)),
            Checked(setting, "AWS_REGION", RegionForm(), "eu-west-2"));
    }

    static int Number(Func<string, string?> setting, string name, int least, int most) =>
        int.TryParse(setting(name), NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number >= least && number <= most
            ? number
            : throw new InvalidOperationException($"{name} has to be a number from {least} to {most}.");

    static string Checked(Func<string, string?> setting, string name, Regex form, string what) =>
        setting(name) is { } value && form.IsMatch(value) ? value : throw new InvalidOperationException($"{name} has to be {what}.");

    [GeneratedRegex(@"^arena-[a-z0-9-]{1,50}\z")]
    private static partial Regex ArenaForm();

    [GeneratedRegex(@"^[a-z]{1,20}\z")]
    private static partial Regex AliasForm();

    [GeneratedRegex(@"^https://[a-z0-9]{10,64}\.lambda-url\.eu-west-2\.on\.aws\z")]
    private static partial Regex AddressForm();

    [GeneratedRegex(@"^eu-west-2\z")]
    private static partial Regex RegionForm();
}
