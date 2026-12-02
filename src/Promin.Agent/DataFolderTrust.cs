using System.Security.AccessControl;
using System.Security.Principal;

namespace Promin.Agent;

/// <summary>
/// Whether the agent's data folder can be trusted, and moving one that cannot out of the way. Any standard user can
/// create folders under <c>%ProgramData%</c> and owns what they make there, while the agent works in its data folder
/// as SYSTEM: a folder, file or link a standard user made in it would let them steer what SYSTEM reads, writes and
/// deletes (#69).
/// </summary>
internal static class DataFolderTrust
{
    /// <summary>
    /// True when <paramref name="path"/> is a folder or file that is not a link and is owned by one of
    /// <paramref name="trustedAccounts"/>. False when it is missing or what it is cannot be read.
    /// </summary>
    public static bool IsOwnedByTrustedAccount(string path, IReadOnlyCollection<SecurityIdentifier> trustedAccounts) =>
        Inspect(path, trustedAccounts, (_, _) => true);

    /// <summary>
    /// True when <paramref name="path"/> is owned by one of <paramref name="trustedAccounts"/> and not a link
    /// (<see cref="IsOwnedByTrustedAccount"/>), allows no other account any access, and, for a file, has a single name
    /// on disk.
    /// </summary>
    public static bool IsTrustedItem(string path, IReadOnlyCollection<SecurityIdentifier> trustedAccounts) =>
        Inspect(path, trustedAccounts, (security, isFolder) =>
            security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier))
                .Cast<FileSystemAccessRule>()
                .All(rule => rule.AccessControlType == AccessControlType.Deny
                    || (rule.IdentityReference is SecurityIdentifier account && trustedAccounts.Contains(account)))
            && (isFolder || NumberOfNames(path) == 1));

    /// <summary>
    /// True when everything under <paramref name="folder"/> is a trusted item (<see cref="IsTrustedItem"/>), hidden
    /// and system items included. Never follows a link or enters a folder that is not trusted. False when a folder in
    /// it cannot be listed.
    /// </summary>
    public static bool HoldsOnlyTrustedItems(string folder, IReadOnlyCollection<SecurityIdentifier> trustedAccounts)
    {
        try
        {
            var everything = new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false };
            return new DirectoryInfo(folder).EnumerateFileSystemInfos("*", everything).All(item =>
                IsTrustedItem(item.FullName, trustedAccounts)
                && (item is not DirectoryInfo inner || HoldsOnlyTrustedItems(inner.FullName, trustedAccounts)));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// Creates <paramref name="folder"/>, and any missing folder above it, owned by the first of
    /// <paramref name="trustedAccounts"/> and open to them alone, inheriting nothing. A folder that already exists is
    /// left as it is.
    /// </summary>
    public static void CreateFolder(string folder, IReadOnlyCollection<SecurityIdentifier> trustedAccounts)
    {
        // Set at creation rather than after it: an administrator's new folders can belong to that administrator alone
        // (a policy setting), and a folder open to %ProgramData%'s Users even briefly could gain items meanwhile.
        var security = new DirectorySecurity();
        security.SetOwner(trustedAccounts.First());
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        foreach (var account in trustedAccounts)
        {
            security.AddAccessRule(new FileSystemAccessRule(
                account, FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None, AccessControlType.Allow));
        }

        security.CreateDirectory(folder);
    }

    /// <summary>
    /// Renames the folder, file or link at <paramref name="path"/> to <c>{path}.untrusted-{time}-{random}</c> beside it,
    /// without opening it, and returns the new path. Throws <see cref="IOException"/> or
    /// <see cref="UnauthorizedAccessException"/> when it cannot be renamed.
    /// </summary>
    public static string MoveAside(string path, DateTime now)
    {
        // The random part keeps anyone from making the new name first.
        var aside = $"{path}.untrusted-{now:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..8]}";
        if (File.GetAttributes(path).HasFlag(FileAttributes.Directory))
        {
            Directory.Move(path, aside);
        }
        else
        {
            File.Move(path, aside);
        }

        return aside;
    }

    /// <summary>
    /// True when <paramref name="path"/> exists, is not a link, is owned by one of <paramref name="trustedAccounts"/>,
    /// and passes <paramref name="andAlso"/>; false when any of it cannot be read.
    /// </summary>
    private static bool Inspect(
        string path, IReadOnlyCollection<SecurityIdentifier> trustedAccounts, Func<FileSystemSecurity, bool, bool> andAlso)
    {
        try
        {
            var attributes = File.GetAttributes(path);
            if (attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                return false;
            }

            var isFolder = attributes.HasFlag(FileAttributes.Directory);
            const AccessControlSections OwnerAndAccess = AccessControlSections.Owner | AccessControlSections.Access;
            FileSystemSecurity security = isFolder
                ? new DirectoryInfo(path).GetAccessControl(OwnerAndAccess)
                : new FileInfo(path).GetAccessControl(OwnerAndAccess);
            return security.GetOwner(typeof(SecurityIdentifier)) is SecurityIdentifier owner
                && trustedAccounts.Contains(owner)
                && andAlso(security, isFolder);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static uint NumberOfNames(string file)
    {
        using var handle = File.OpenHandle(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return NativeMethods.GetFileInformationByHandle(handle, out var information) ? information.NumberOfLinks : 0;
    }
}
