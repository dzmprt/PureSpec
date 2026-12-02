using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Books.Infrastructure;

/// <summary>
/// Dependency injection.
/// </summary>
public static class DependencyInjection
{
    /// <summary>
    /// Add application services.
    /// </summary>
    /// <param name="services"><see cref="IServiceProvider"/>.</param>
    /// <returns><see cref="IServiceProvider"/></returns>
    public static IServiceCollection AddPersistenceServices(this IServiceCollection services)
    {
        return services
            .AddSingleton<InMemoryDatabase>()
            .AddDbContext<DbContext, ApplicationDbContext>((provider, options) =>
                options.UseSqlite(provider.GetRequiredService<InMemoryDatabase>().ConnectionString));
    }

    private sealed class InMemoryDatabase : IDisposable
    {
        private readonly SqliteConnection _keepAliveConnection;

        public InMemoryDatabase()
        {
            ConnectionString = new SqliteConnectionStringBuilder
            {
                DataSource = $"Books-{Guid.NewGuid():N}",
                Mode = SqliteOpenMode.Memory,
                Cache = SqliteCacheMode.Shared,
                Pooling = false
            }.ToString();

            // SQLite keeps the named database alive while at least one connection is open.
            _keepAliveConnection = new SqliteConnection(ConnectionString);
            _keepAliveConnection.Open();
        }

        public string ConnectionString { get; }

        public void Dispose() => _keepAliveConnection.Dispose();
    }
}
