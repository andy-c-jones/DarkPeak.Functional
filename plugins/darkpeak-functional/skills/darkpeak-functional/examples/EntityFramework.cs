using System.Linq.Expressions;
using DarkPeak.Functional;
using DarkPeak.Functional.EntityFramework;
using DarkPeak.Functional.Extensions;
using Microsoft.EntityFrameworkCore;

namespace Examples.EntityFramework;

// EF-owned and mutable: it never leaves the data layer.
public sealed class ProductEntity
{
    public int Id { get; set; }

    public string Name { get; set; } = "";

    public decimal Price { get; set; }
}

public sealed class ShopContext(DbContextOptions<ShopContext> options) : DbContext(options)
{
    public DbSet<ProductEntity> Products => Set<ProductEntity>();
}

public sealed record Product(int Id, string Name, decimal Price);

public sealed record NewProduct(string Name, decimal Price);

public sealed class ProductStore(ShopContext db)
{
    // Filter and order on the entity, and project into the record last. A Where or OrderBy written against the
    // constructor projection does not translate and fails at run time ("could not be translated").
    private static readonly Expression<Func<ProductEntity, Product>> ToProduct = p => new Product(p.Id, p.Name, p.Price);

    private IQueryable<ProductEntity> Entities => db.Products.AsNoTracking();

    public Task<Result<List<Product>, Error>> ListAsync(CancellationToken cancellationToken) =>
        Entities.OrderBy(p => p.Name).Select(ToProduct).ToListResultAsync(cancellationToken);

    public Task<Result<Product, Error>> GetAsync(int id, CancellationToken cancellationToken) =>
        Entities
            .Where(p => p.Id == id)
            .Select(ToProduct)
            .FirstOrDefaultResultAsync(cancellationToken)
            .Bind(product => product.ToResult<Product, Error>(
                new NotFoundError { Message = $"Product {id} was not found", ResourceType = "Product", ResourceId = id.ToString() }));

    public Task<Result<bool, Error>> NameTakenAsync(string name, CancellationToken cancellationToken) =>
        Entities.Where(p => p.Name == name).AnyResultAsync(cancellationToken);

    public Task<Result<Product, Error>> AddAsync(NewProduct product, CancellationToken cancellationToken)
    {
        var entity = new ProductEntity { Name = product.Name, Price = product.Price };
        db.Products.Add(entity);
        return db.SaveChangesResultAsync(cancellationToken)
            .Map(_ => new Product(entity.Id, entity.Name, entity.Price));
    }

    // The delegate must save itself; the transaction commits on Success and rolls back on Failure or an exception.
    public Task<Result<int, Error>> AddAllAsync(IEnumerable<NewProduct> products, CancellationToken cancellationToken) =>
        db.ExecuteInTransactionAsync(
            context =>
            {
                context.Set<ProductEntity>().AddRange(products.Select(p => new ProductEntity { Name = p.Name, Price = p.Price }));
                return context.SaveChangesResultAsync(cancellationToken);
            },
            cancellationToken);
}

public static class StoreMessages
{
    public static string Describe(Error error) => error switch
    {
        NotFoundError notFound => notFound.Message,
        ConcurrencyError concurrency => $"Changed by someone else: {string.Join(", ", concurrency.ConflictingEntries)}",
        SaveChangesError { SqlState: "23505" } => "That value already exists",
        EntityFrameworkError { Code: "CANCELLED" } => "The request was cancelled",
        Error other => other.Message,
    };
}
