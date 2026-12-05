using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using MIO.Infrastructure;
using Xunit;

[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace MIO2.Tests.Infrastructure;

/// <summary>
/// One application host and one disposable database shared by the API tests.
/// The database is created by applying the real migrations and dropped afterwards.
/// </summary>
public sealed class ApiFixture : IAsyncLifetime
{
    public PmoApiFactory Factory { get; } = new();
    public TestData Data { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        TestDatabase.DropLeftovers();
        TestDatabase.EnsureSafe(Factory.Database.ConnectionString);

        using var scope = Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        TestDatabase.EnsureSafe(db.Database.GetConnectionString()!);
        await db.Database.MigrateAsync();

        Data = new TestData(Factory);
    }

    public Task DisposeAsync()
    {
        Factory.Dispose();
        Factory.Database.Drop();
        return Task.CompletedTask;
    }

    public async Task<T> WithDbAsync<T>(Func<AppDbContext, Task<T>> action)
    {
        using var scope = Factory.Services.CreateScope();
        return await action(scope.ServiceProvider.GetRequiredService<AppDbContext>());
    }

    public async Task WithDbAsync(Func<AppDbContext, Task> action)
    {
        using var scope = Factory.Services.CreateScope();
        await action(scope.ServiceProvider.GetRequiredService<AppDbContext>());
    }
}

[CollectionDefinition(Name)]
public sealed class ApiCollection : ICollectionFixture<ApiFixture>
{
    public const string Name = "api";
}
