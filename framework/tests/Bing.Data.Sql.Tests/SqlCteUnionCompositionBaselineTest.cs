using System.Data;
using Bing.Data.Sql.Builders;
using Bing.Data.Sql.Builders.Params;
using Bing.Data.Sql.Tests.Samples;
using Moq;

namespace Bing.Data.Sql.Tests;

/// <summary>为 CTE 和集合操作的 Builder 与 Fluent 组合保留现有语义。</summary>
public sealed class SqlCteUnionCompositionBaselineTest
{
    /// <summary>Fluent 片段组合保留显式共享的逻辑键和每次请求的绑定值。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FluentCteAndUnion_SharedLogicalKey_UsesOneExplicitBinding(bool all)
    {
        var key = new SqlParameterKey("request", "tenant");
        var cte = new SqlQueryFragment("select @tenant as Id", new[] { new SqlParam("tenant", 1, DbType.Int32) })
            .WithParameterKey("tenant", key);
        var branch = new SqlQueryFragment("select :owner as Id", new[] { new SqlParam(":owner", 2, DbType.Int32) })
            .WithParameterKey(":owner", key);
        var root = new TestSqlBuilder().Select("*").From("selected");
        var query = SqlQueryRuntimeFactory.CreateQuery(Mock.Of<ISqlQueryPlanExecutor>(), root);
        query.With("selected", cte);
        if (all) query.UnionAll(branch); else query.Union(branch);
        var template = root.ToTemplate();
        var shape = new SqlQueryShapeTemplate(template.CreateFragment());
        var operation = all ? "Union All" : "Union";
        var expected = "With [selected] \r\nAs (select @tenant as Id)\r\n(Select * \r\nFrom [selected] \r\n) \r\n" + operation +
            " \r\n(select @tenant as Id \r\n)";

        var original = "With [selected] \r\nAs (select @tenant as Id)\r\n(Select * \r\nFrom [selected] \r\n) \r\n" + operation +
            " \r\n(select @owner as Id \r\n)";
        Assert.Equal(original, query.ToSql());
        Assert.Equal(original, template.Sql);
        Assert.Throws<InvalidOperationException>(() => shape.RenderWithKeys(0, null));
        foreach (var value in new[] { 23, 42 })
        {
            var rendered = shape.RenderWithKeys(0, new Dictionary<SqlParameterKey, object> { [key] = value });
            Assert.Equal(expected, rendered.Sql);
            Assert.Equal(key, Assert.Single(rendered.Slots));
            var parameter = Assert.Single(rendered.Parameters);
            Assert.Equal("@tenant", parameter.Name);
            Assert.Equal(value, parameter.Value);
        }
    }

    /// <summary>CTE 注册时复制分支，主查询与分支相同的别名及参数名各自隔离。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Cte_BuilderAndFluent_CaptureBranchAndIsolateAliasesAndParameters(bool fluent)
    {
        var source = new TestSqlBuilder().Select("s.Id").From("archive", "s").Where("s.Id", 7);
        var root = new TestSqlBuilder().Select("s.Id").From("selected", "s").Where("s.Id", 9);
        var executor = Mock.Of<ISqlQueryPlanExecutor>();
        var query = SqlQueryRuntimeFactory.CreateQuery(executor, root);
        if (fluent)
            query.With("selected", SqlQueryRuntimeFactory.CreateQuery(executor, source));
        else
            root.With("selected", source);
        source.Where("s.Id", 99);

        const string expected = "With [selected] \r\nAs (Select [s].[Id] \r\nFrom [archive] As [s] \r\nWhere [s].[Id]=@_p_1)\r\nSelect [s].[Id] \r\nFrom [selected] As [s] \r\nWhere [s].[Id]=@_p_0";
        Assert.Equal(expected, fluent ? query.ToSql() : root.ToSql());
        Assert.Equal(new[] { ("@_p_0", (object)9), ("@_p_1", (object)7) },
            root.GetParams().Select(p => (p.Key, p.Value)).ToArray());
    }

    /// <summary>集合分支在注册时克隆并去除排序分页，后续修改不影响已注册副本。</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void Union_BuilderAndFluent_CaptureBranchAndClearBranchPaging(bool fluent, bool all)
    {
        var source = new TestSqlBuilder().Select("s.Id").From("archive", "s")
            .Where("s.Id", 7).OrderBy("s.Id").Skip(5).Take(2);
        var root = new TestSqlBuilder().Select("s.Id").From("samples", "s").Where("s.Id", 9);
        var executor = Mock.Of<ISqlQueryPlanExecutor>();
        var query = SqlQueryRuntimeFactory.CreateQuery(executor, root);
        if (fluent)
        {
            var branch = SqlQueryRuntimeFactory.CreateQuery(executor, source);
            if (all) query.UnionAll(branch); else query.Union(branch);
        }
        else
        {
            if (all) root.UnionAll(source); else root.Union(source);
        }
        source.Where("s.Id", 99);

        var operation = all ? "Union All" : "Union";
        var expected = "(Select [s].[Id] \r\nFrom [samples] As [s] \r\nWhere [s].[Id]=@_p_0 \r\n) \r\n" + operation +
            " \r\n(Select [s].[Id] \r\nFrom [archive] As [s] \r\nWhere [s].[Id]=@_p_1 \r\n)";
        Assert.Equal(expected, fluent ? query.ToSql() : root.ToSql());
        Assert.Equal(new[] { ("@_p_0", (object)9), ("@_p_1", (object)7) },
            root.GetParams().Select(p => (p.Key, p.Value)).ToArray());
        Assert.Equal("Select [s].[Id] \r\nFrom [archive] As [s] \r\nWhere [s].[Id]=@_p_0 And [s].[Id]=@_p_3 \r\nOrder By [s].[Id] \r\nOffset @_p_1 Rows Fetch Next @_p_2 Rows Only", source.ToSql());
        Assert.Equal(new[] { ("@_p_0", (object)7), ("@_p_1", (object)5), ("@_p_2", (object)2), ("@_p_3", (object)99) },
            source.GetParams().Select(p => (p.Key, p.Value)).ToArray());
    }
}
