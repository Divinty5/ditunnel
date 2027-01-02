namespace DiTunnel.Core.Connection;

public sealed record InstalledApplication(string Id, string Name)
{
    public override string ToString() => Name;
}

public interface IInstalledApplicationProvider
{
    Task<IReadOnlyList<InstalledApplication>> GetInstalledApplicationsAsync(CancellationToken cancellationToken = default);
}

public static class InstalledApplicationDiscovery
{
    public static Task<IReadOnlyList<InstalledApplication>> LoadFreshAsync(
        Func<IReadOnlyList<InstalledApplication>> load, CancellationToken cancellationToken = default) =>
        Task.Run(load, cancellationToken).WaitAsync(cancellationToken);
}
