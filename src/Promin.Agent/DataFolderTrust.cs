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
    /// True when <paramref name="path"/> is a folder or file that is not a link, is owned by one of
    /// <paramref name="trustedOwners"/>, and, for a file, has a single name on disk. False when it is missing or what
    /// it is cannot be read.
    /// </summary>
    public static bool IsTrustedItem(string path, IReadOnlyCollection<SecurityIdentifier> trustedOwners)
    {
        try
        {
            var attributes = File.GetAttributes(path);
            if (attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                return false;
            }

            var isFolder = attributes.HasFlag(FileAttributes.Directory);
            FileSystemSecurity security = isFolder
                ? new DirectoryInfo(path).GetAccessControl(AccessControlSections.Owner)
                : new FileInfo(path).GetAccessControl(AccessControlSections.Owner);
            return security.GetOwner(typeof(SecurityIdentifier)) is SecurityIdentifier owner
                && trustedOwners.Contains(owner)
                && (isFolder || NumberOfNames(path) == 1);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// True when everything under <paramref name="folder"/> is a trusted item (<see cref="IsTrustedItem"/>), hidden
    /// and system items included. Never follows a link or enters a folder that is not trusted. False when a folder in
    /// it cannot be listed.
    /// </summary>
    public static bool HoldsOnlyTrustedItems(string folder, IReadOnlyCollection<SecurityIdentifier> trustedOwners)
    {
        try
        {
            var everything = new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false };
            return new DirectoryInfo(folder).EnumerateFileSystemInfos("*", everything).All(item =>
                IsTrustedItem(item.FullName, trustedOwners)
                && (item is not DirectoryInfo inner || HoldsOnlyTrustedItems(inner.FullName, trustedOwners)));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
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

    private static uint NumberOfNames(string file)
    {
        using var handle = File.OpenHandle(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return NativeMethods.GetFileInformationByHandle(handle, out var information) ? information.NumberOfLinks : 0;
    }
}
