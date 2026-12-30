namespace Trion.Plugins.Sdk.Database;

/// <summary>
/// Which auth-database layout (and password-hash scheme) the emulator uses.
/// Numeric values match Trion.Desktop's <c>SelectedDatabases</c> setting.
/// </summary>
public enum AuthSchema
{
    /// <summary>TrinityCore 3.3.5a -- <c>sha_pass_hash</c> column.</summary>
    TrinityCore335  = 0,
    /// <summary>AzerothCore -- binary salt + verifier (legacy SHA-1 SRP6).</summary>
    AzerothCore     = 1,
    /// <summary>CMaNGOS / VMaNGOS -- hex <c>v</c> + <c>s</c> columns.</summary>
    CMaNGOS         = 2,
    /// <summary>TrinityCore master / ArgusCore (Legion+) -- <c>battlenet_accounts</c> + <c>account</c>.</summary>
    TrinityCoreBnet = 3,
    /// <summary>TrinityCore Cataclysm / SkyFire MoP -- binary salt + verifier (GruntSRP6).</summary>
    GruntSrp6       = 4,
    /// <summary>TrinityCore 3.3.5 today (since 2020): binary salt + verifier, <c>account_access.AccountID</c> / <c>SecurityLevel</c>. SDK 2.11.</summary>
    TrinityCore     = 5,
    /// <summary>ArgusCore (Legion 7.3.5): the Battle.net layout of <see cref="TrinityCoreBnet"/>. SDK 2.11.</summary>
    ArgusCore       = 6,
    /// <summary>vMaNGOS: the hex <c>v</c> + <c>s</c> layout of <see cref="CMaNGOS"/>. SDK 2.11.</summary>
    VMaNGOS         = 7,
}

/// <summary>What each <see cref="AuthSchema"/> is called, for a list to pick from.</summary>
public static class AuthSchemas
{
    /// <summary>Every emulator, in the order a list shows them.</summary>
    public static readonly IReadOnlyList<(AuthSchema Schema, string Name)> All =
    [
        (AuthSchema.AzerothCore,     "AzerothCore"),
        (AuthSchema.TrinityCore,     "TrinityCore 3.3.5"),
        (AuthSchema.TrinityCoreBnet, "TrinityCore Wotlk Classic, Cataclysm Classic, master"),
        (AuthSchema.ArgusCore,       "ArgusCore"),
        (AuthSchema.CMaNGOS,         "CMaNGOS"),
        (AuthSchema.VMaNGOS,         "vMaNGOS"),
        (AuthSchema.TrinityCore335,  "TrinityCore 3.3.5 before 2020 (sha_pass_hash)"),
        (AuthSchema.GruntSrp6,       "SkyFire MoP, older TrinityCore Cataclysm"),
    ];

    public static string NameOf(AuthSchema schema) => All.FirstOrDefault(a => a.Schema == schema).Name ?? schema.ToString();

    /// <summary>The emulator a game server's core and expansion mean ("trinitycore" + "legion" from ArgusCore's address).</summary>
    public static AuthSchema? For(string? core, string? expansion, string? name = null)
    {
        core = (core ?? "").ToLowerInvariant();
        if ((name ?? "").Contains("argus", StringComparison.OrdinalIgnoreCase) || core.Contains("argus")) return AuthSchema.ArgusCore;
        return core switch
        {
            "azerothcore" => AuthSchema.AzerothCore,
            "cmangos"     => AuthSchema.CMaNGOS,
            "vmangos"     => AuthSchema.VMaNGOS,
            "trinitycore" => (expansion ?? "").ToLowerInvariant() is "wotlk" or "" ? AuthSchema.TrinityCore : AuthSchema.TrinityCoreBnet,
            _             => null,
        };
    }
}

/// <summary>
/// Connection to the emulator's auth database. <see cref="Password"/> is never
/// returned by <see cref="IEmulatorDatabase.GetSettingsAsync"/> (it comes back
/// null); pass null to <see cref="IEmulatorDatabase.SaveSettingsAsync"/> to keep
/// the stored password.
/// </summary>
public sealed record EmulatorDbSettings(
    string     Host,
    int        Port,
    string     User,
    string?    Password,
    string     AuthDatabase,
    AuthSchema Schema);

public sealed record RealmInfo(
    int    Id,
    string Name,
    string Address,
    string LocalAddress,
    string LocalSubnetMask,
    int    Port,
    int    GameBuild);

public sealed record DbResult(bool Ok, string? Error = null)
{
    public static DbResult Success { get; } = new(true);
    public static DbResult Fail(string error) => new(false, error);
}

public sealed record DbConnectionTest(bool Ok, string Message, TimeSpan Latency);

/// <summary>
/// Realmlist and account management on the emulator's auth database -- the
/// Trion.Web counterpart of Trion.Desktop's Database Editor. The host computes
/// all password hashes/SRP6 verifiers; plugins only pass plain values.
/// Write operations return <see cref="DbResult"/> instead of throwing on SQL errors.
/// </summary>
public interface IEmulatorDatabase
{
    /// <summary>True once connection settings have been saved.</summary>
    Task<bool> IsConfiguredAsync(CancellationToken ct = default);

    /// <summary>Stored settings with <see cref="EmulatorDbSettings.Password"/> = null, or null if not configured.</summary>
    Task<EmulatorDbSettings?> GetSettingsAsync(CancellationToken ct = default);

    Task SaveSettingsAsync(EmulatorDbSettings settings, CancellationToken ct = default);

    /// <summary>Tests <paramref name="settings"/> (a null password means the stored one), or the saved settings when null.</summary>
    Task<DbConnectionTest> TestConnectionAsync(EmulatorDbSettings? settings = null, CancellationToken ct = default);

    // -- Realmlist ---------------------------------------------------------------

    /// <summary>Throws when the database is unreachable or not configured -- the other members return <see cref="DbResult"/>.</summary>
    Task<IReadOnlyList<RealmInfo>> GetRealmsAsync(CancellationToken ct = default);
    Task<DbResult> CreateRealmAsync(RealmInfo realm, CancellationToken ct = default);
    Task<DbResult> SaveRealmAsync(RealmInfo realm, CancellationToken ct = default);
    Task<DbResult> DeleteRealmAsync(int realmId, CancellationToken ct = default);
    Task<DbResult> UpdateRealmAddressAsync(int realmId, string address, CancellationToken ct = default);

    // -- Accounts ----------------------------------------------------------------

    /// <param name="expansion">0 = Classic, 1 = TBC, 2 = WotLK, ... (ignored by CMaNGOS).</param>
    Task<DbResult> CreateAccountAsync(string username, string password, string email, int expansion, CancellationToken ct = default);
    Task<DbResult> SetGmLevelAsync(string username, int gmLevel, CancellationToken ct = default);
    Task<DbResult> ChangePasswordAsync(string username, string newPassword, CancellationToken ct = default);
}
