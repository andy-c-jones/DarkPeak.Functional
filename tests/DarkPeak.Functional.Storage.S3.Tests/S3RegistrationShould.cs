using Amazon.S3;
using Microsoft.Extensions.DependencyInjection;

namespace DarkPeak.Functional.Storage.S3.Tests;

public sealed class S3RegistrationShould
{
    private static (ServiceProvider Provider, S3Harness Harness) Build(Action<IServiceCollection, S3Harness> register)
    {
        var harness = new S3Harness();
        var services = new ServiceCollection();
        register(services, harness);
        return (services.BuildServiceProvider(), harness);
    }

    [Test]
    public async Task Resolve_a_keyed_store_that_is_wrapped_for_telemetry_and_shared()
    {
        var (provider, harness) = Build((services, h) =>
            services.AddS3ObjectStore("exports", o => { o.Client = h.Client; o.Bucket = h.Fake.Bucket; }));
        await using var _ = provider;
        using var __ = harness;

        var first = provider.GetRequiredKeyedService<IObjectStore>("exports");
        var second = provider.GetRequiredKeyedService<IObjectStore>("exports");

        await Assert.That(first).IsSameReferenceAs(second);
        await Assert.That(first).IsNotTypeOf<S3ObjectStore>();
        await Assert.That(provider.GetKeyedService<IObjectStore>("other")).IsNull();
    }

    [Test]
    public async Task Register_distinct_stores_under_distinct_keys()
    {
        var one = new S3Harness();
        var two = new S3Harness();
        var services = new ServiceCollection();
        services.AddS3ObjectStore("one", o => { o.Client = one.Client; o.Bucket = one.Fake.Bucket; });
        services.AddS3ObjectStore("two", o => { o.Client = two.Client; o.Bucket = two.Fake.Bucket; });
        await using var provider = services.BuildServiceProvider();
        using var _ = one;
        using var __ = two;

        var storeOne = provider.GetRequiredKeyedService<IObjectStore>("one");
        var storeTwo = provider.GetRequiredKeyedService<IObjectStore>("two");
        await storeOne.PutAsync(S3Harness.Key("only-one"), ResultAssert.Source([1]), WriteMode.CreateOnly).Ok();

        await Assert.That(storeOne).IsNotSameReferenceAs(storeTwo);
        await Assert.That(one.Fake.Has("only-one")).IsTrue();
        await Assert.That(two.Fake.Has("only-one")).IsFalse();
    }

    [Test]
    public async Task Fall_back_to_the_unkeyed_client_when_none_is_configured()
    {
        var (provider, harness) = Build((services, h) =>
        {
            services.AddSingleton<IAmazonS3>(h.Client);
            services.AddS3ObjectStore("exports", o => o.Bucket = h.Fake.Bucket);
        });
        await using var _ = provider;
        using var __ = harness;

        var store = provider.GetRequiredKeyedService<IObjectStore>("exports");
        await store.PutAsync(S3Harness.Key("via-di"), ResultAssert.Source([1]), WriteMode.CreateOnly).Ok();

        await Assert.That(harness.Fake.Has("via-di")).IsTrue();
    }

    [Test]
    public async Task Let_the_configuration_pick_a_keyed_client_from_the_provider()
    {
        var (provider, harness) = Build((services, h) =>
        {
            services.AddKeyedSingleton<IAmazonS3>("exports-client", h.Client);
            services.AddS3ObjectStore("exports", (sp, o) =>
            {
                o.Client = sp.GetRequiredKeyedService<IAmazonS3>("exports-client");
                o.Bucket = h.Fake.Bucket;
            });
        });
        await using var _ = provider;
        using var __ = harness;

        var store = provider.GetRequiredKeyedService<IObjectStore>("exports");
        await store.PutAsync(S3Harness.Key("keyed"), ResultAssert.Source([1]), WriteMode.CreateOnly).Ok();

        await Assert.That(harness.Fake.Has("keyed")).IsTrue();
    }

    [Test]
    public async Task Not_dispose_the_client_when_the_container_is_disposed()
    {
        var harness = new S3Harness();
        var services = new ServiceCollection();
        services.AddS3ObjectStore("k", o => { o.Client = harness.Client; o.Bucket = harness.Fake.Bucket; });
        var provider = services.BuildServiceProvider();
        _ = provider.GetRequiredKeyedService<IObjectStore>("k");

        await provider.DisposeAsync();
        var result = await harness.Store.PutAsync(S3Harness.Key("still-works"), ResultAssert.Source([1]), WriteMode.CreateOnly);
        harness.Dispose();

        await Assert.That(result is Success<Unit, Error>).IsTrue();
    }

    [Test]
    public async Task Refuse_to_resolve_without_a_bucket()
    {
        var (provider, harness) = Build((services, h) => services.AddS3ObjectStore("k", o => o.Client = h.Client));
        await using var _ = provider;
        using var __ = harness;

        await Assert.That(() => provider.GetRequiredKeyedService<IObjectStore>("k")).Throws<ArgumentException>();
    }

    [Test]
    public async Task Refuse_to_resolve_without_a_client()
    {
        var services = new ServiceCollection();
        services.AddS3ObjectStore("k", o => o.Bucket = "bucket-name");
        await using var provider = services.BuildServiceProvider();

        await Assert.That(() => provider.GetRequiredKeyedService<IObjectStore>("k")).Throws<ArgumentException>();
    }

    [Test]
    public async Task Refuse_a_null_service_key_or_configuration()
    {
        var services = new ServiceCollection();

        await Assert.That(() => services.AddS3ObjectStore(null!, (Action<S3ObjectStoreOptions>)(_ => { }))).Throws<ArgumentNullException>();
        await Assert.That(() => services.AddS3ObjectStore("k", (Action<S3ObjectStoreOptions>)null!)).Throws<ArgumentNullException>();
    }
}

public sealed class S3ObjectStoreConstructionShould
{
    private static S3ObjectStore Create(Action<S3ObjectStoreOptions> configure, S3Harness harness)
    {
        var options = new S3ObjectStoreOptions { Client = harness.Client, Bucket = harness.Fake.Bucket };
        configure(options);
        return new S3ObjectStore(options);
    }

    [Test]
    public async Task Refuse_missing_or_invalid_settings()
    {
        using var h = new S3Harness();

        await Assert.That(() => new S3ObjectStore(null!)).Throws<ArgumentNullException>();
        await Assert.That(() => Create(o => o.Client = null, h)).Throws<ArgumentException>();
        await Assert.That(() => Create(o => o.Bucket = "", h)).Throws<ArgumentException>();
        await Assert.That(() => Create(o => o.Bucket = "   ", h)).Throws<ArgumentException>();
        await Assert.That(() => Create(o => o.ListPageSize = 0, h)).Throws<ArgumentException>();
        await Assert.That(() => Create(o => o.ListPageSize = 1001, h)).Throws<ArgumentException>();
        await Assert.That(() => Create(o => o.PartSize = 1024, h)).Throws<ArgumentException>();
        await Assert.That(() => Create(o => o.PartSize = S3ObjectStoreOptions.MaximumPartSizeBytes + 1, h)).Throws<ArgumentException>();
    }

    [Test]
    public async Task Accept_the_documented_limits()
    {
        using var h = new S3Harness();

        Create(o => { o.ListPageSize = 1; o.PartSize = S3ObjectStoreOptions.MinimumPartSizeBytes; }, h);
        Create(o => { o.ListPageSize = 1000; o.PartSize = S3ObjectStoreOptions.MaximumPartSizeBytes; }, h);

        await Assert.That(new S3ObjectStoreOptions().PartSize).IsEqualTo(8 * 1024 * 1024);
        await Assert.That(S3ObjectStore.ProviderName).IsEqualTo("s3");
    }

    [Test]
    public async Task Ignore_later_changes_to_the_options_it_was_built_from()
    {
        using var h = new S3Harness();
        var options = new S3ObjectStoreOptions { Client = h.Client, Bucket = h.Fake.Bucket };
        var store = new S3ObjectStore(options);

        options.Bucket = "changed";
        await store.PutAsync(S3Harness.Key("k"), ResultAssert.Source([1]), WriteMode.CreateOnly).Ok();

        await Assert.That(h.Fake.Has("k")).IsTrue();
    }
}
