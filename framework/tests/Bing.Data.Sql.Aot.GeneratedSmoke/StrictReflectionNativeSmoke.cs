using Bing.Data.Sql;
using Bing.Data.Sql.Configs;
using Bing.Data.Sql.Metadata;
using Bing.Dapper;
using Microsoft.Extensions.DependencyInjection;

/// <summary>验证关闭宿主反射后的生成参数映射与模型门控。</summary>
internal static class StrictReflectionNativeSmoke
{
    private const string SwitchName = "Bing.Data.Sql.ReflectionFallbackEnabled";
    private const string Sql = "SELECT Name FROM GeneratedRows WHERE Id=@Id AND Name=@Name";

    private static EntityModelMetadata CreateModel() => new(typeof(StrictMapInput), "GeneratedRows", null,
        new[]
        {
            EntityPropertyMetadata.CreateGenerated(nameof(StrictMapInput.Id), typeof(long), true, true,
                isKey: true, generatedGetter: source => ((StrictMapInput)source).ReadId()),
            EntityPropertyMetadata.CreateGenerated(nameof(StrictMapInput.Name), typeof(string), true, true,
                generatedGetter: source => ((StrictMapInput)source).ReadName())
        });

    internal static void Register(IServiceCollection services) => services.AddSqlGeneratedModels(new[] { CreateModel() });

    internal static void Run(ISqlQueryFactory queries, IServiceProvider services)
    {
        var previouslyEnabled = !AppContext.TryGetSwitch(SwitchName, out var enabled) || enabled;
        try
        {
            // 先以兼容模式预热已登记模型，再关闭宿主反射覆盖暖缓存准入。
            AppContext.SetSwitch(SwitchName, true);
            var model = CreateModel();
            var resolver = new DefaultEntityMappingResolver(new RegisteredEntityModelMetadataProvider(model));
            var warm = resolver.Resolve(typeof(StrictMapInput), null);
            AppContext.SetSwitch(SwitchName, false);
            Check(AppContext.TryGetSwitch(SwitchName, out var current) && !current, "host reflection switch");
            Check(services.GetRequiredService<SqlMetadataOptions>().ExecutionMode == SqlExecutionMode.GeneratedOnly,
                "generated-only execution mode");
            Check(ReferenceEquals(warm, resolver.Resolve(typeof(StrictMapInput), null)) &&
                warm.Model == model && warm.FindColumn(nameof(StrictMapInput.Id)) != null,
                "registered model remains available after host switch");
            Console.WriteLine("STRICT_REFLECTION_REGISTERED_MODEL_PASS");

            var strictResolver = new DefaultEntityMappingResolver(new RegisteredEntityModelMetadataProvider(model),
                options: new SqlMetadataOptions { ExecutionMode = SqlExecutionMode.GeneratedOnly });
            ExpectNotSupported(() => strictResolver.GetDescriptor(typeof(StrictMapInput)), "missing PropertyInfo descriptor");
            Console.WriteLine("STRICT_REFLECTION_DESCRIPTOR_REJECTED_PASS");

            using var query = queries.Create();
            var input = new StrictMapInput { Id = 1, Name = "updated" };
            var map = new SqlParameterMap<StrictMapInput>().UseSource(input)
                .Map("Id", row => row.Id).Map("Name", row => row.Name);
            var first = query.Sql(Sql, map);
            Check(first.CommandText == Sql && first.Single<string>() == "updated", "mapped text SQL and first row");
            var firstReads = input.GetterReads;
            input.Id = 2;
            input.Name = "second";
            var second = query.Sql(Sql, map);
            Check(second.CommandText == Sql && second.Single<string>() == "second" &&
                firstReads > 0 && input.GetterReads > firstReads, "mapped text SQL and current values");
            Console.WriteLine("STRICT_REFLECTION_REGISTERED_MAP_SQLITE_PASS");

            var dictionaryMap = new SqlParameterMap<StrictMapInput>()
                .UseSource(new Dictionary<string, object> { ["Id"] = 1L, ["Name"] = "updated" })
                .Map("Id", row => row.Id).Map("Name", row => row.Name);
            var dictionary = query.Sql(Sql, dictionaryMap);
            Check(dictionary.CommandText == Sql && dictionary.Single<string>() == "updated", "dictionary map");
            var explicitMap = new SqlParameterMap<StrictMapInput>()
                .Add("Id", row => row.Id, 2L).Add("Name", row => row.Name, "second");
            var explicitValues = query.Sql(Sql, explicitMap);
            Check(explicitValues.CommandText == Sql && explicitValues.Single<string>() == "second", "explicit map values");
            Console.WriteLine("STRICT_REFLECTION_DICTIONARY_EXPLICIT_PASS");

            var unregistered = new UnregisteredInput();
            var unregisteredMap = new SqlParameterMap<StrictMapInput>().UseSource(unregistered).Map("Id", row => row.Id);
            ExpectNotSupported(() => query.Sql("SELECT @Id", unregisteredMap).Scalar<long>(), "unregistered map source");
            ExpectNotSupported(() => query.Sql("SELECT @Id", unregistered).Scalar<long>(), "unregistered parameter object");
            Check(unregistered.Reads == 0, "unregistered getters were not invoked");
            Console.WriteLine("STRICT_REFLECTION_UNREGISTERED_REJECTED_PASS");

            var dynamicParameters = new global::Dapper.DynamicParameters();
            dynamicParameters.Add("Id", 1L);
            ExpectNotSupported(() => query.Sql("SELECT @Id", dynamicParameters).Scalar<long>(), "Dapper DynamicParameters");
            Console.WriteLine("STRICT_REFLECTION_DYNAMIC_PARAMETERS_REJECTED_PASS");
        }
        finally
        {
            AppContext.SetSwitch(SwitchName, previouslyEnabled);
        }
    }

    private static void Check(bool condition, string name)
    {
        if (!condition)
            throw new InvalidOperationException("Strict reflection smoke: " + name);
    }

    private static void ExpectNotSupported(Action action, string name)
    {
        try { action(); }
        catch (NotSupportedException) { return; }
        throw new InvalidOperationException("Strict reflection smoke accepted " + name);
    }

    private sealed class StrictMapInput
    {
        public long Id { get; set; }
        public string Name { get; set; }
        public int GetterReads { get; private set; }
        public long ReadId() { GetterReads++; return Id; }
        public string ReadName() { GetterReads++; return Name; }
    }

    private sealed class UnregisteredInput
    {
        public int Reads { get; private set; }
        public long Id { get { Reads++; return 1; } }
    }
}
