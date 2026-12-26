using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Paqueteria.Infrastructure.Database.Pooling;

namespace Locations.Infrastructure.Retention;

/// <summary>
/// The Worker credential of the Locations retention step, never the API's. SCL-007: the Worker's one
/// <c>paqueteria_worker</c> pool, shared with every other Worker module and built on first use.
/// </summary>
internal sealed class LocationsWorkerDataSource([FromKeyedServices(RuntimeDatabaseRole.Worker)] RuntimeDataSource pool)
{
    public NpgsqlDataSource DataSource => pool.DataSource;
}
