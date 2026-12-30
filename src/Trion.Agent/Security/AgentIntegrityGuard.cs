using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;

namespace Trion.Agent.Security;

/// <summary>
/// The Agent starts processes for Trion, so when it runs as root / Administrator nobody else
/// may be able to swap its files: whoever can replace the Agent (or a DLL next to it) runs
/// code with its rights. At startup it refuses to run elevated from a program file or folder
/// that an ordinary user can change. (It replaced a self-hash check that could never work:
/// a program can't carry its own SHA-256, writing it in changes the hash.)
/// </summary>
public static class AgentIntegrityGuard
{
    public static void Check()
    {
        var exe = Environment.ProcessPath;
        if (exe is null || !IsElevated()) return;   // same rights as its user: nothing to gain

        var dir = Path.GetDirectoryName(exe)!;
        var problem = WritableByOthers(exe) ?? WritableByOthers(dir);
        if (problem is null) return;

        Console.Error.WriteLine(
            $"[Agent] Refusing to start: {problem}. The Agent runs with administrator rights, so only " +
            "administrators (root) may be able to change its files. Fix the permissions of " +
            $"'{dir}' (for example: install it under Program Files or /opt, owned by root).");
        Environment.Exit(1);
    }

    public static bool IsElevated()
    {
        if (OperatingSystem.IsWindows())
        {
            using var id = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator) || id.IsSystem;
        }
        return Environment.UserName == "root";
    }

    /// <summary>
    /// Why the agent, running elevated, must not start <paramref name="executablePath"/>, or null (security.md S-08).
    /// Whoever can change the program, or put a DLL next to it, would run code with the agent's rights. Linux needs
    /// no check: a game server runs as the program's owner, never root (<see cref="Handlers.ProcessLaunchHandler"/>).
    /// </summary>
    public static string? WhyNotStartElevated(string executablePath)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(executablePath));
        var problem = WritableByOthers(executablePath) ?? (dir is null ? null : WritableByOthers(dir));
        return problem is null ? null :
            $"Trion runs with administrator rights, so it only starts programs that only administrators can change: {problem}. " +
            $"Install the server under Trion's folder, or remove other users' write access from '{dir}'.";
    }

    /// <summary>Why <paramref name="path"/> can be changed by a non-administrator, or null.</summary>
    public static string? WritableByOthers(string path)
    {
        try
        {
            return OperatingSystem.IsWindows() ? WindowsWritable(path) : UnixWritable(path);
        }
        catch (Exception ex)
        {
            return $"could not read the permissions of '{path}' ({ex.Message})";
        }
    }

    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    private static string? UnixWritable(string path)
    {
        var mode = File.GetUnixFileMode(path);
        if ((mode & (UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)) != 0)
            return $"'{path}' is writable by its group or by everyone";

        // The owner can always change it, so the owner must be root
        var stat = Process.Start(new ProcessStartInfo("stat", ["-c", "%u", path])
        {
            RedirectStandardOutput = true,
            UseShellExecute        = false,
        })!;
        var uid = stat.StandardOutput.ReadToEnd().Trim();
        stat.WaitForExit();
        return uid == "0" ? null : $"'{path}' is owned by user id {uid}, not root";
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static string? WindowsWritable(string path)
    {
        // Accounts that may write: the system and administrators (and the owner, TrustedInstaller)
        var trusted = new[]
        {
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            new SecurityIdentifier("S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464"), // TrustedInstaller
            new SecurityIdentifier(WellKnownSidType.CreatorOwnerSid, null),
        };
        const FileSystemRights Write = FileSystemRights.WriteData | FileSystemRights.AppendData |
                                       FileSystemRights.Delete | FileSystemRights.ChangePermissions |
                                       FileSystemRights.TakeOwnership | FileSystemRights.WriteAttributes;

        FileSystemSecurity acl = Directory.Exists(path)
            ? new DirectoryInfo(path).GetAccessControl()
            : new FileInfo(path).GetAccessControl();

        foreach (FileSystemAccessRule rule in acl.GetAccessRules(true, true, typeof(SecurityIdentifier)))
        {
            if (rule.AccessControlType != AccessControlType.Allow || (rule.FileSystemRights & Write) == 0) continue;
            if ((rule.PropagationFlags & PropagationFlags.InheritOnly) != 0) continue;   // applies to what is inside only
            var sid = (SecurityIdentifier)rule.IdentityReference;
            if (trusted.Any(t => t.Equals(sid))) continue;
            var name = sid.Translate(typeof(NTAccount)).Value;
            return $"'{path}' can be changed by {name}";
        }
        return null;
    }
}
