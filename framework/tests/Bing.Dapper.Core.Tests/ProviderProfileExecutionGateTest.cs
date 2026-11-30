using System.Collections;
using System.Data;
using System.Data.Common;
using Bing.Data;
using Bing.Data.Enums;
using Bing.Data.Sql;
using Bing.Data.Sql.Builders;
using Bing.Data.Sql.Builders.Mutations;
using Bing.Data.Sql.Builders.Mutations.Accessors;
using Bing.Data.Sql.Builders.Params;
using Bing.Data.Sql.Configs;
using Bing.Data.Sql.Mutations;
using Bing.Data.Sql.Metadata;
using Bing.Dapper;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Moq.Protected;
using Xunit;

namespace Bing.Dapper.Core.Tests;

/// <summary>
/// Provider Profile 执行能力 Gate 测试。
/// </summary>
[Collection("Strict parameter reflection switch")]
public sealed class ProviderProfileExecutionGateTest
{
    /// <summary>
    /// 测试目的：冻结描述未声明 Returning 能力时，同步入口必须在连接打开前以 ProviderImplementationGap 拒绝。
    /// </summary>
    /// <param name="failureReason">能力不可用时应报告的失败原因。</param>
    [Theory]
    [InlineData(SqlCapabilityFailureReason.DatabaseUnsupported)]
    [InlineData(SqlCapabilityFailureReason.ProviderImplementationGap)]
    public void ExecuteReturning_WhenDescriptionProfileDisablesReturning_ShouldRejectBeforeConnectionOpen(
        SqlCapabilityFailureReason failureReason)
    {
        // Arrange
        var connection = CreateConnection();
        var profile = new SqlProviderProfile
        {
            Mutation = new SqlProviderMutationCapabilities
            {
                SupportsReturning = false,
                ReturningFailureReason = failureReason
            }
        };
        using var serviceProvider = CreateServiceProvider(profile);
        using var executor = new ProfileGateExecutor(serviceProvider, CreateOptions(connection.Object));
        var description = CreateReturningDescription(profile);

        // Act
        var exception = Assert.Throws<NotSupportedException>(() => executor.ExecuteReturning<int>(description));

        // Assert
        Assert.Equal("写入命令 Provider test.profile-gate 未声明 Returning 能力，不能执行。", exception.Message);
        Assert.True(SqlCapabilityFailure.TryGetReason(exception, out var reason));
        Assert.Equal(failureReason, reason);
        connection.Verify(item => item.Open(), Times.Never);
        connection.Verify(item => item.CreateCommand(), Times.Never);
    }

    /// <summary>
    /// 测试目的：冻结描述未声明 Returning 能力时，异步入口必须与同步入口在连接访问前使用相同结构化 Gate。
    /// </summary>
    /// <param name="failureReason">能力不可用时应报告的失败原因。</param>
    [Theory]
    [InlineData(SqlCapabilityFailureReason.DatabaseUnsupported)]
    [InlineData(SqlCapabilityFailureReason.ProviderImplementationGap)]
    public async Task ExecuteReturningAsync_WhenDescriptionProfileDisablesReturning_ShouldRejectBeforeConnectionOpen(
        SqlCapabilityFailureReason failureReason)
    {
        // Arrange
        var connection = CreateConnection();
        var profile = new SqlProviderProfile
        {
            Mutation = new SqlProviderMutationCapabilities
            {
                SupportsReturning = false,
                ReturningFailureReason = failureReason
            }
        };
        using var serviceProvider = CreateServiceProvider(profile);
        using var executor = new ProfileGateExecutor(serviceProvider, CreateOptions(connection.Object));
        var description = CreateReturningDescription(profile);

        // Act
        var exception = await Assert.ThrowsAsync<NotSupportedException>(() =>
            executor.ExecuteReturningAsync<int>(description));

        // Assert
        Assert.Equal("写入命令 Provider test.profile-gate 未声明 Returning 能力，不能执行。", exception.Message);
        Assert.True(SqlCapabilityFailure.TryGetReason(exception, out var reason));
        Assert.Equal(failureReason, reason);
        connection.Verify(item => item.Open(), Times.Never);
        connection.Verify(item => item.CreateCommand(), Times.Never);
    }

    /// <summary>
    /// 测试目的：预取消应先于普通 Mutation 描述的参数与 Provider 校验执行。
    /// </summary>
    [Fact]
    public async Task ExecuteMutationAsync_WhenCancellationRequested_ShouldCancelBeforeDescriptionValidation()
    {
        // Arrange
        using var serviceProvider = CreateServiceProvider(new SqlProviderProfile());
        using var executor = new ProfileGateExecutor(serviceProvider, CreateOptions(CreateConnection().Object));
        using var cancellationTokenSource = new CancellationTokenSource();
        cancellationTokenSource.Cancel();

        // Act and Assert
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => executor.ExecuteWriteAsync(null,
            cancellationToken: cancellationTokenSource.Token));
        Assert.Equal(0, executor.ExecuteBeforeCount);
    }

    /// <summary>
    /// 测试目的：预取消应先于 Returning Mutation 描述的参数与能力校验执行。
    /// </summary>
    [Fact]
    public async Task ExecuteReturningAsync_WhenCancellationRequested_ShouldCancelBeforeDescriptionValidation()
    {
        // Arrange
        using var serviceProvider = CreateServiceProvider(new SqlProviderProfile());
        using var executor = new ProfileGateExecutor(serviceProvider, CreateOptions(CreateConnection().Object));
        using var cancellationTokenSource = new CancellationTokenSource();
        cancellationTokenSource.Cancel();

        // Act and Assert
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => executor.ExecuteReturningAsync<int>(null,
            cancellationToken: cancellationTokenSource.Token));
        Assert.Equal(0, executor.ExecuteBeforeCount);
    }

    /// <summary>
    /// 测试目的：Provider 禁用事务时，事务作用域应在打开连接前拒绝。
    /// </summary>
    [Fact]
    public void BeginTransactionScope_WhenProviderDisablesTransactions_ShouldRejectBeforeConnectionOpen()
    {
        // Arrange
        var connection = CreateConnection();
        using var serviceProvider = CreateServiceProvider(new SqlProviderProfile
        {
            Transaction = new SqlProviderTransactionCapabilities { SupportsTransactions = false }
        });
        using var query = new ProfileGateQuery(serviceProvider, CreateOptions(connection.Object));
        var queryFactory = new Mock<ISqlQueryFactory>();
        queryFactory.Setup(factory => factory.Create(null)).Returns(query);
        var executorFactory = new Mock<ISqlExecutorFactory>();
        var factory = new SqlTransactionScopeFactory(queryFactory.Object, executorFactory.Object);

        // Act
        var exception = Assert.Throws<NotSupportedException>(() => factory.Begin());

        // Assert
        Assert.Contains("不支持本地事务", exception.Message);
        connection.Verify(item => item.Open(), Times.Never);
        connection.Verify(item => item.BeginTransaction(It.IsAny<IsolationLevel>()), Times.Never);
    }

    /// <summary>
    /// 测试目的：Provider 禁用存储过程时，执行型过程入口应在创建命令前拒绝。
    /// </summary>
    /// <param name="failureReason">存储过程能力不可用时应报告的失败原因。</param>
    [Theory]
    [InlineData(SqlCapabilityFailureReason.DatabaseUnsupported)]
    [InlineData(SqlCapabilityFailureReason.ProviderImplementationGap)]
    public void ExecuteProcedure_WhenProviderDisablesStoredProcedures_ShouldRejectBeforeCommandCreation(
        SqlCapabilityFailureReason failureReason)
    {
        // Arrange
        var connection = CreateConnection();
        using var serviceProvider = CreateServiceProvider(new SqlProviderProfile
        {
            Procedure = new SqlProviderProcedureCapabilities
            {
                SupportsStoredProcedures = false,
                StoredProceduresFailureReason = failureReason
            }
        });
        using var executor = new ProfileGateExecutor(serviceProvider, CreateOptions(connection.Object));

        // Act
        var exception = Assert.Throws<NotSupportedException>(() => executor.ExecuteProcedure("UpdateReport"));

        // Assert
        Assert.True(SqlCapabilityFailure.TryGetReason(exception, out var reason));
        Assert.Equal(failureReason, reason);
        connection.Verify(item => item.Open(), Times.Never);
        connection.Verify(item => item.CreateCommand(), Times.Never);
    }

    /// <summary>
    /// 测试目的：Provider 仅禁用输出参数时，过程输出参数应在创建命令前拒绝。
    /// </summary>
    /// <param name="failureReason">输出参数能力不可用时应报告的失败原因。</param>
    [Theory]
    [InlineData(SqlCapabilityFailureReason.DatabaseUnsupported)]
    [InlineData(SqlCapabilityFailureReason.ProviderImplementationGap)]
    public void ExecuteProcedure_WhenProviderDisablesOutputParameters_ShouldRejectBeforeCommandCreation(
        SqlCapabilityFailureReason failureReason)
    {
        // Arrange
        var connection = CreateConnection();
        using var serviceProvider = CreateServiceProvider(new SqlProviderProfile
        {
            Procedure = new SqlProviderProcedureCapabilities
            {
                SupportsStoredProcedures = true,
                SupportsOutputParameters = false,
                OutputParametersFailureReason = failureReason
            }
        });
        using var executor = new ProfileGateExecutor(serviceProvider, CreateOptions(connection.Object));
        var parameters = new[] { new SqlParam("result", null, direction: ParameterDirection.Output) };

        // Act
        var exception = Assert.Throws<NotSupportedException>(() => executor.ExecuteProcedure("GetReport", parameters));

        // Assert
        Assert.True(SqlCapabilityFailure.TryGetReason(exception, out var reason));
        Assert.Equal(failureReason, reason);
        Assert.Contains("不支持存储过程输出参数", exception.Message);
        connection.Verify(item => item.Open(), Times.Never);
        connection.Verify(item => item.CreateCommand(), Times.Never);
    }

    /// <summary>
    /// 测试目的：原生 Dapper 输出参数仅能在命令物化后识别时，Provider 仍应在执行命令前拒绝。
    /// </summary>
    /// <param name="direction">原生 Dapper 参数的方向。</param>
    /// <param name="failureReason">输出参数能力不可用时应报告的失败原因。</param>
    [Theory]
    [InlineData(ParameterDirection.Output, SqlCapabilityFailureReason.DatabaseUnsupported)]
    [InlineData(ParameterDirection.Output, SqlCapabilityFailureReason.ProviderImplementationGap)]
    [InlineData(ParameterDirection.InputOutput, SqlCapabilityFailureReason.DatabaseUnsupported)]
    [InlineData(ParameterDirection.InputOutput, SqlCapabilityFailureReason.ProviderImplementationGap)]
    [InlineData(ParameterDirection.ReturnValue, SqlCapabilityFailureReason.DatabaseUnsupported)]
    [InlineData(ParameterDirection.ReturnValue, SqlCapabilityFailureReason.ProviderImplementationGap)]
    public void ExecuteProcedure_WhenDynamicParametersContainUnsupportedOutput_ShouldRejectBeforeCommandExecution(
        ParameterDirection direction, SqlCapabilityFailureReason failureReason)
    {
        // Arrange
        var command = CreateCommand();
        var connection = CreateConnection(command.Object);
        using var serviceProvider = CreateServiceProvider(new SqlProviderProfile
        {
            Procedure = new SqlProviderProcedureCapabilities
            {
                SupportsStoredProcedures = true,
                SupportsOutputParameters = false,
                OutputParametersFailureReason = failureReason
            }
        });
        using var executor = new ProfileGateExecutor(serviceProvider, CreateOptions(connection.Object));
        var parameters = new global::Dapper.DynamicParameters();
        parameters.Add("result", dbType: DbType.Int32, direction: direction);

        // Act
        var exception = Assert.Throws<NotSupportedException>(() => executor.ExecuteProcedure("GetReport", parameters));

        // Assert
        Assert.True(SqlCapabilityFailure.TryGetReason(exception, out var reason));
        Assert.Equal(failureReason, reason);
        Assert.Contains("不支持存储过程输出参数", exception.Message);
        connection.Verify(item => item.Open(), Times.Never);
        connection.Verify(item => item.CreateCommand(), Times.Never);
        command.Verify(item => item.ExecuteNonQuery(), Times.Never);
    }

    /// <summary>
    /// 测试目的：原生 Dapper 纯输入参数不应被输出参数能力门禁误拒绝。
    /// </summary>
    [Fact]
    public void ExecuteProcedure_WhenDynamicParametersContainOnlyInput_ShouldExecute()
    {
        // Arrange
        var command = CreateCommand();
        command.SetupProperty(item => item.CommandType);
        command.Setup(item => item.ExecuteNonQuery()).Returns(1);
        var connection = CreateConnection(command.Object);
        using var serviceProvider = CreateServiceProvider(new SqlProviderProfile
        {
            Procedure = new SqlProviderProcedureCapabilities
            {
                SupportsStoredProcedures = true,
                SupportsOutputParameters = false
            }
        });
        using var executor = new ProfileGateExecutor(serviceProvider, CreateOptions(connection.Object));
        var parameters = new global::Dapper.DynamicParameters();
        parameters.Add("reportId", 1);

        // Act
        var result = executor.ExecuteProcedure("GetReport", parameters);

        // Assert
        Assert.Equal(1, result.Result);
        Assert.Equal(CommandType.StoredProcedure, command.Object.CommandType);
        Assert.Same(result, executor.LastCompletionResult);
        command.Verify(item => item.ExecuteNonQuery(), Times.Once);
    }

    /// <summary>
    /// 测试目的：过程查询描述应在 Dapper 输出参数物化后、读取命令前应用 Provider 输出能力门禁。
    /// </summary>
    [Fact]
    public void ProcedureDescription_WhenDynamicParametersContainUnsupportedOutput_ShouldRejectBeforeCommandExecution()
    {
        // Arrange
        var command = CreateCommand();
        var connection = CreateConnection(command.Object);
        using var serviceProvider = CreateServiceProvider(new SqlProviderProfile
        {
            Procedure = new SqlProviderProcedureCapabilities
            {
                SupportsStoredProcedures = true,
                SupportsOutputParameters = false
            }
        });
        using var query = new ProfileGateQuery(serviceProvider, CreateOptions(connection.Object));
        var parameters = new global::Dapper.DynamicParameters();
        parameters.Add("result", dbType: DbType.Int32, direction: ParameterDirection.Output);

        // Act
        var exception = Assert.Throws<NotSupportedException>(() => query.Procedure("GetReport", parameters)
            .ExecuteList<int>());

        // Assert
        Assert.Contains("不支持存储过程输出参数", exception.Message);
        connection.Verify(item => item.Open(), Times.Never);
        connection.Verify(item => item.CreateCommand(), Times.Never);
        command.Verify(item => item.ExecuteReader(), Times.Never);
    }

    /// <summary>
    /// 测试目的：Provider 禁用流式读取时，异步流枚举应在打开连接前拒绝。
    /// </summary>
    /// <param name="failureReason">流式读取能力不可用时应报告的失败原因。</param>
    [Theory]
    [InlineData(SqlCapabilityFailureReason.DatabaseUnsupported)]
    [InlineData(SqlCapabilityFailureReason.ProviderImplementationGap)]
    public async Task AsAsyncEnumerable_WhenProviderDisablesStreaming_ShouldRejectBeforeConnectionOpen(
        SqlCapabilityFailureReason failureReason)
    {
        // Arrange
        var connection = CreateConnection();
        using var serviceProvider = CreateServiceProvider(new SqlProviderProfile
        {
            Execution = new SqlProviderExecutionCapabilities
            {
                SupportsStreaming = false,
                StreamingFailureReason = failureReason
            }
        });
        using var query = new ProfileGateQuery(serviceProvider, CreateOptions(connection.Object));

        // Act
        var exception = await Assert.ThrowsAsync<NotSupportedException>(async () =>
        {
            await foreach (var _ in query.Sql("Select 1").AsAsyncEnumerable<int>())
            {
            }
        });

        // Assert
        Assert.True(SqlCapabilityFailure.TryGetReason(exception, out var reason));
        Assert.Equal(failureReason, reason);
        connection.Verify(item => item.Open(), Times.Never);
        connection.Verify(item => item.CreateCommand(), Times.Never);
    }

    /// <summary>
    /// 测试目的：预取消必须先于流式能力校验执行，避免调用方收到与已取消操作无关的 Provider 配置异常。
    /// </summary>
    [Fact]
    public async Task AsAsyncEnumerable_WhenCancellationRequested_ShouldCancelBeforeStreamingValidation()
    {
        // Arrange
        var connection = CreateConnection();
        using var serviceProvider = CreateServiceProvider(new SqlProviderProfile
        {
            Execution = new SqlProviderExecutionCapabilities { SupportsStreaming = false }
        });
        using var query = new ProfileGateQuery(serviceProvider, CreateOptions(connection.Object));
        using var cancellationTokenSource = new CancellationTokenSource();
        cancellationTokenSource.Cancel();

        // Act and Assert
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (var _ in query.Sql("Select 1").AsAsyncEnumerable<int>(
                               cancellationToken: cancellationTokenSource.Token))
            {
            }
        });
        connection.Verify(item => item.Open(), Times.Never);
        connection.Verify(item => item.CreateCommand(), Times.Never);
    }

    /// <summary>
    /// 测试目的：Provider 禁用取消时，携带可取消令牌的异步原生命令应在打开连接前拒绝。
    /// </summary>
    /// <param name="failureReason">取消能力不可用时应报告的失败原因。</param>
    [Theory]
    [InlineData(SqlCapabilityFailureReason.DatabaseUnsupported)]
    [InlineData(SqlCapabilityFailureReason.ProviderImplementationGap)]
    public async Task ExecuteSqlAsync_WhenProviderDisablesCancellation_ShouldRejectBeforeConnectionOpen(
        SqlCapabilityFailureReason failureReason)
    {
        // Arrange
        var connection = CreateConnection();
        using var serviceProvider = CreateServiceProvider(new SqlProviderProfile
        {
            Execution = new SqlProviderExecutionCapabilities
            {
                SupportsCancellation = false,
                CancellationFailureReason = failureReason
            }
        });
        using var executor = new ProfileGateExecutor(serviceProvider, CreateOptions(connection.Object));
        using var cancellationTokenSource = new CancellationTokenSource();

        // Act
        var exception = await Assert.ThrowsAsync<NotSupportedException>(() => executor.ExecuteSqlAsync("Select 1",
            cancellationToken: cancellationTokenSource.Token));

        // Assert
        Assert.True(SqlCapabilityFailure.TryGetReason(exception, out var reason));
        Assert.Equal(failureReason, reason);
        connection.Verify(item => item.Open(), Times.Never);
        connection.Verify(item => item.CreateCommand(), Times.Never);
    }

    /// <summary>
    /// 测试目的：预取消的直接异步命令应在执行 Hook 前取消，不能被跳过 Hook 吞掉。
    /// </summary>
    [Fact]
    public async Task ExecuteSqlAsync_WhenCancelledBeforeExecution_ShouldThrowBeforeExecuteBefore()
    {
        // Arrange
        var connection = CreateConnection();
        using var serviceProvider = CreateServiceProvider(new SqlProviderProfile());
        using var executor = new ProfileGateExecutor(serviceProvider, CreateOptions(connection.Object))
        {
            SkipBeforeExecution = true
        };
        using var cancellationTokenSource = new CancellationTokenSource();
        cancellationTokenSource.Cancel();

        // Act
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => executor.ExecuteSqlAsync("Select 1",
            cancellationToken: cancellationTokenSource.Token));

        // Assert
        Assert.Equal(0, executor.ExecuteBeforeCount);
        connection.Verify(item => item.Open(), Times.Never);
        connection.Verify(item => item.CreateCommand(), Times.Never);
    }

    /// <summary>文本命令使用输出能力，保留命令类型、参数方向和本次执行的输出快照。</summary>
    [Theory]
    [InlineData(false, SqlExecutionMode.GeneratedOnly)]
    [InlineData(true, SqlExecutionMode.GeneratedOnly)]
    [InlineData(false, SqlExecutionMode.Compatible)]
    [InlineData(true, SqlExecutionMode.Compatible)]
    public async Task ExecuteSqlWithOutput_ShouldBindTextCommandAndSnapshotOutputs(bool asynchronous, SqlExecutionMode mode)
    {
        const string sql = "Update reports Set Status = @status Where Id = 1 Returning Status Into @result";
        var output = new Mock<DbParameter>();
        output.SetupAllProperties();
        var input = new Mock<DbParameter>();
        input.SetupAllProperties();
        var command = new Mock<DbCommand>();
        command.SetupAllProperties();
        command.Protected().SetupGet<DbParameterCollection>("DbParameterCollection")
            .Returns(new Mock<DbParameterCollection>().Object);
        command.Protected().SetupSequence<DbParameter>("CreateDbParameter").Returns(input.Object).Returns(output.Object);
        int Complete()
        {
            Assert.Equal(sql, command.Object.CommandText);
            Assert.Equal(CommandType.Text, command.Object.CommandType);
            Assert.Equal(12, command.Object.CommandTimeout);
            Assert.Equal("approved", input.Object.Value);
            Assert.Equal(ParameterDirection.Output, output.Object.Direction);
            Assert.Equal(DbType.String, output.Object.DbType);
            Assert.Equal(32, output.Object.Size);
            output.Object.Value = "approved";
            return 1;
        }
        command.Setup(item => item.ExecuteNonQuery()).Returns(Complete);
        command.Setup(item => item.ExecuteNonQueryAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Complete);
        var connection = new Mock<DbConnection>();
        connection.SetupGet(item => item.State).Returns(ConnectionState.Open);
        connection.Protected().Setup<DbCommand>("CreateDbCommand").Returns(command.Object);
        using var services = CreateServiceProvider(new SqlProviderProfile
        {
            Procedure = new SqlProviderProcedureCapabilities { SupportsOutputParameters = true }
        }, mode);
        var parameters = new[]
        {
            new SqlParam("status", "approved"),
            new SqlParam("result", null, DbType.String, ParameterDirection.Output, size: 32)
        };
        (int AffectedRows, ISqlOutputParameterAccessor OutputParameters) result;
        using (ISqlExecutor executor = new ProfileGateExecutor(services, CreateOptions(connection.Object)))
            result = asynchronous ? await executor.ExecuteSqlWithOutputAsync(sql, parameters, 12)
                : executor.ExecuteSqlWithOutput(sql, parameters, 12);

        output.Object.Value = "later";
        Assert.Equal(1, result.AffectedRows);
        Assert.Equal("approved", result.OutputParameters.GetValue<string>("@RESULT"));
        Assert.False(result.OutputParameters.TryGetValue<string>("status", out _));
        Assert.Null(parameters[1].Value);
        command.Verify(item => item.ExecuteNonQuery(), asynchronous ? Times.Never() : Times.Once());
        command.Verify(item => item.ExecuteNonQueryAsync(It.IsAny<CancellationToken>()),
            asynchronous ? Times.Once() : Times.Never());
    }

    /// <summary>当前 Provider 禁用输出参数时，在访问连接之前拒绝文本写入。</summary>
    [Fact]
    public void ExecuteSqlWithOutput_WhenProviderDisablesOutput_ShouldRejectBeforeCommandCreation()
    {
        var connection = CreateConnection();
        using var services = CreateServiceProvider(new SqlProviderProfile());
        using ISqlExecutor executor = new ProfileGateExecutor(services, CreateOptions(connection.Object));
        var parameters = new[] { new SqlParam("result", null, DbType.Int32, ParameterDirection.Output) };

        var exception = Assert.Throws<NotSupportedException>(() =>
            executor.ExecuteSqlWithOutput("Delete From reports Where Id = 1 Returning Id Into @result", parameters));

        Assert.True(SqlCapabilityFailure.TryGetReason(exception, out var reason));
        Assert.Equal(SqlCapabilityFailureReason.ProviderImplementationGap, reason);
        connection.Verify(item => item.CreateCommand(), Times.Never);
    }

    /// <summary>预取消先于输出能力验证和命令创建。</summary>
    [Fact]
    public async Task ExecuteSqlWithOutputAsync_WhenCancelled_ShouldRejectBeforeCommandCreation()
    {
        var connection = CreateConnection();
        using var services = CreateServiceProvider(new SqlProviderProfile());
        using ISqlExecutor executor = new ProfileGateExecutor(services, CreateOptions(connection.Object));
        var parameters = new[] { new SqlParam("result", null, DbType.Int32, ParameterDirection.Output) };
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => executor.ExecuteSqlWithOutputAsync(
            "Delete From reports Where Id = 1 Returning Id Into @result", parameters, cancellationToken: cancellation.Token));

        connection.Verify(item => item.CreateCommand(), Times.Never);
    }

    /// <summary>
    /// 创建 ADO 连接测试替身。
    /// </summary>
    /// <returns>返回状态为关闭的 ADO 连接测试替身。</returns>
    private static Mock<IDbConnection> CreateConnection()
    {
        var connection = new Mock<IDbConnection>();
        connection.SetupGet(item => item.State).Returns(ConnectionState.Closed);
        return connection;
    }

    /// <summary>
    /// 创建 ADO 连接测试替身。
    /// </summary>
    /// <param name="command">Dapper 创建的命令。</param>
    /// <returns>返回配置为创建指定命令的 ADO 连接测试替身。</returns>
    private static Mock<IDbConnection> CreateConnection(IDbCommand command)
    {
        var connection = CreateConnection();
        connection.Setup(item => item.CreateCommand()).Returns(command);
        return connection;
    }

    /// <summary>
    /// 创建可由 Dapper 物化参数的测试命令。
    /// </summary>
    /// <returns>返回包含可用参数集合和参数工厂的命令测试替身。</returns>
    private static Mock<IDbCommand> CreateCommand()
    {
        var command = new Mock<IDbCommand>();
        command.SetupGet(item => item.Parameters).Returns(new TestDbParameterCollection());
        command.Setup(item => item.CreateParameter()).Returns(new TestDbParameter());
        return command;
    }

    /// <summary>
    /// 创建固定到测试 Provider 的 SQL 选项。
    /// </summary>
    /// <param name="connection">绑定到 SQL 选项的 ADO 连接。</param>
    /// <returns>返回绑定指定连接和测试 Provider 的 SQL 选项。</returns>
    private static SqlOptions CreateOptions(IDbConnection connection)
    {
        var options = new SqlOptions { Connection = connection, DatabaseType = DatabaseType.SqlServer };
        options.SetDatabaseContext(new DatabaseContext
        {
            DbKey = "profile-gate",
            DataSource = new SqlDataSourceDescriptor
            {
                Key = "profile-gate",
                DatabaseType = DatabaseType.SqlServer,
                ProviderKey = ProfileGateProvider.ProviderKey
            }
        });
        return options;
    }

    /// <summary>
    /// 创建注册指定 Profile Provider 的测试服务容器。
    /// </summary>
    /// <param name="profile">要注册到测试容器的 Provider 能力配置。</param>
    /// <param name="mode">SQL 执行模式。</param>
    /// <param name="models">可选的生成式模型提供器。</param>
    /// <returns>返回注册指定 Profile Provider 的服务容器。</returns>
    private static ServiceProvider CreateServiceProvider(SqlProviderProfile profile,
        SqlExecutionMode mode = SqlExecutionMode.Compatible, IEntityModelMetadataProvider models = null)
    {
        var services = new ServiceCollection();
        services.AddSqlCore();
        services.ConfigureSqlMetadata(options => options.ExecutionMode = mode);
        if (models != null)
            services.AddSingleton(models);
        services.AddSingleton<ISqlProvider>(new ProfileGateProvider(profile));
        return services.BuildServiceProvider();
    }

    /// <summary>
    /// 创建冻结的 Returning 写入命令。
    /// </summary>
    /// <param name="profile">命令创建时使用的 Provider Profile。</param>
    /// <returns>包含 Returning 标记的独立写入命令。</returns>
    private static SqlWriteCommand CreateReturningDescription(SqlProviderProfile profile)
    {
        return new SqlWriteCommand("Update reports Set Status = @status Returning Id", Array.Empty<SqlParam>(),
            new ProfileGateProvider(profile), SqlOperationKind.Update, true);
    }

    /// <summary>
    /// 支持执行 Gate 验证的最小 Query。
    /// </summary>
    private sealed class ProfileGateQuery : SqlQueryBase
    {
        /// <summary>
        /// 初始化一个 <see cref="ProfileGateQuery" /> 类型的实例。
        /// </summary>
        /// <param name="serviceProvider">用于解析当前测试服务的服务提供程序。</param>
        /// <param name="options">用于初始化实例的配置选项。</param>
        public ProfileGateQuery(IServiceProvider serviceProvider, SqlOptions options) : base(serviceProvider, options)
        {
        }

        public SqlPreparedCommand PrepareTextPlan(string sql, object parameters) =>
            PrepareCommand(SqlQueryPlan.Create(sql, parameters));

        /// <inheritdoc />
        protected override ISqlBuilder CreateSqlBuilder() => null;
    }

    /// <summary>
    /// 支持执行 Gate 验证的最小 Executor。
    /// </summary>
    private sealed class ProfileGateExecutor : SqlExecutorBase
    {
        /// <summary>
        /// 初始化一个 <see cref="ProfileGateExecutor" /> 类型的实例。
        /// </summary>
        /// <param name="serviceProvider">用于解析当前测试服务的服务提供程序。</param>
        /// <param name="options">用于初始化实例的配置选项。</param>
        public ProfileGateExecutor(IServiceProvider serviceProvider, SqlOptions options) : base(serviceProvider, options)
        {
        }

        /// <summary>
        /// 获取或设置是否让执行前 Hook 返回跳过。
        /// </summary>
        public bool SkipBeforeExecution { get; set; }

        /// <summary>
        /// 获取或设置执行前 Hook 调用次数。
        /// </summary>
        public int ExecuteBeforeCount { get; private set; }

        /// <summary>获取执行完成时交给业务回调的结果。</summary>
        public object LastCompletionResult { get; private set; }

        /// <inheritdoc />
        protected override bool ExecuteBefore()
        {
            ExecuteBeforeCount++;
            return SkipBeforeExecution == false;
        }

        /// <inheritdoc />
        protected override void ExecuteAfter(object result) => LastCompletionResult = result;

        /// <inheritdoc />
        protected override ISqlBuilder CreateSqlBuilder() => null;
    }

    /// <summary>
    /// 仅公开统一 Profile 的测试 Provider。
    /// </summary>
    private sealed class ProfileGateProvider : ISqlProvider, ISqlProviderProfileProvider
    {
        /// <summary>
        /// Provider 能力门控测试使用的稳定标识，值为 <c>test.profile-gate</c>。
        /// </summary>
        public const string ProviderKey = "test.profile-gate";

        /// <summary>
        /// 初始化一个 <see cref="ProfileGateProvider" /> 类型的实例。
        /// </summary>
        /// <param name="profile">用于测试 SQL 提供程序执行能力的配置档案。</param>
        public ProfileGateProvider(SqlProviderProfile profile) => Profile = profile;

        /// <inheritdoc />
        public string Key => ProviderKey;

        /// <inheritdoc />
        public DatabaseType DatabaseType => DatabaseType.SqlServer;

        /// <inheritdoc />
        public IDialect Dialect { get; } = new Mock<IDialect>().Object;

        /// <inheritdoc />
        public ISqlClauseFactory ClauseFactory { get; } = new Mock<ISqlClauseFactory>().Object;

        /// <inheritdoc />
        public ISqlTableReferenceParser TableReferenceParser { get; } = new Mock<ISqlTableReferenceParser>().Object;

        /// <inheritdoc />
        public ISqlPaginationRenderer PaginationRenderer { get; } = new Mock<ISqlPaginationRenderer>().Object;

        /// <inheritdoc />
        public IParameterManagerFactory ParameterManagerFactory { get; } = new Mock<IParameterManagerFactory>().Object;

        /// <inheritdoc />
        public IParamLiteralsResolver ParamLiteralsResolver { get; } = new Mock<IParamLiteralsResolver>().Object;

        /// <inheritdoc />
        public SqlProviderProfile Profile { get; }
    }

    /// <summary>
    /// 供 Dapper 参数物化使用的可变参数集合。
    /// </summary>
    private sealed class TestDbParameterCollection : IDataParameterCollection
    {
        /// <summary>
        /// 存储集合中的数据库参数。
        /// </summary>
        private readonly List<IDbDataParameter> _items = new();

        /// <inheritdoc />
        public object this[string parameterName]
        {
            get => _items.FirstOrDefault(item => item.ParameterName == parameterName);
            set => throw new NotSupportedException();
        }

        /// <inheritdoc />
        public object this[int index]
        {
            get => _items[index];
            set => throw new NotSupportedException();
        }

        /// <inheritdoc />
        public bool IsFixedSize => false;

        /// <inheritdoc />
        public bool IsReadOnly => false;

        /// <inheritdoc />
        public int Count => _items.Count;

        /// <inheritdoc />
        public bool IsSynchronized => false;

        /// <inheritdoc />
        public object SyncRoot { get; } = new();

        /// <inheritdoc />
        public int Add(object value)
        {
            _items.Add((IDbDataParameter)value);
            return _items.Count - 1;
        }

        /// <inheritdoc />
        public void Clear() => _items.Clear();

        /// <inheritdoc />
        public bool Contains(string parameterName) => _items.Any(item => item.ParameterName == parameterName);

        /// <inheritdoc />
        public bool Contains(object value) => _items.Contains((IDbDataParameter)value);

        /// <inheritdoc />
        public void CopyTo(Array array, int index) => _items.ToArray().CopyTo(array, index);

        /// <inheritdoc />
        public IEnumerator GetEnumerator() => _items.GetEnumerator();

        /// <inheritdoc />
        public int IndexOf(string parameterName) => _items.FindIndex(item => item.ParameterName == parameterName);

        /// <inheritdoc />
        public int IndexOf(object value) => _items.IndexOf((IDbDataParameter)value);

        /// <inheritdoc />
        public void Insert(int index, object value) => _items.Insert(index, (IDbDataParameter)value);

        /// <inheritdoc />
        public void Remove(object value) => _items.Remove((IDbDataParameter)value);

        /// <inheritdoc />
        public void RemoveAt(string parameterName)
        {
            var index = IndexOf(parameterName);
            if (index >= 0)
                _items.RemoveAt(index);
        }

        /// <inheritdoc />
        public void RemoveAt(int index) => _items.RemoveAt(index);
    }

    /// <summary>
    /// 供 Dapper 物化参数使用的最小数据库参数。
    /// </summary>
    private sealed class TestDbParameter : IDbDataParameter
    {
        /// <inheritdoc />
        public byte Precision { get; set; }

        /// <inheritdoc />
        public byte Scale { get; set; }

        /// <inheritdoc />
        public int Size { get; set; }

        /// <inheritdoc />
        public DbType DbType { get; set; }

        /// <inheritdoc />
        public ParameterDirection Direction { get; set; } = ParameterDirection.Input;

        /// <inheritdoc />
        public bool IsNullable => true;

        /// <inheritdoc />
        public string ParameterName { get; set; }

        /// <inheritdoc />
        public string SourceColumn { get; set; }

        /// <inheritdoc />
        public DataRowVersion SourceVersion { get; set; }

        /// <inheritdoc />
        public object Value { get; set; }
    }

    /// <summary>
    /// 严格生成模式不能在过程描述阶段探测 Dapper 动态参数的反射元数据。
    /// </summary>
    [Fact]
    public void ProcedureDescription_WhenGeneratedOnly_ShouldRejectDynamicParameters()
    {
        var connection = CreateConnection();
        using var services = CreateServiceProvider(new SqlProviderProfile
        {
            Procedure = new SqlProviderProcedureCapabilities
            {
                SupportsStoredProcedures = true,
                SupportsOutputParameters = true
            }
        }, SqlExecutionMode.GeneratedOnly);
        using var query = new ProfileGateQuery(services, CreateOptions(connection.Object));
        var parameters = new global::Dapper.DynamicParameters();
        parameters.Add("value", 7);

        Assert.Throws<NotSupportedException>(() => query.Procedure("GetReport", parameters));
        connection.Verify(item => item.Open(), Times.Never);
        connection.Verify(item => item.CreateCommand(), Times.Never);
    }

    /// <summary>
    /// 严格生成模式不能在过程能力检查阶段读取映射的普通对象源。
    /// </summary>
    [Fact]
    public void ProcedureDescription_WhenGeneratedOnly_ShouldRejectObjectMapBeforeReadingIt()
    {
        var connection = CreateConnection();
        using var services = CreateServiceProvider(new SqlProviderProfile
        {
            Procedure = new SqlProviderProcedureCapabilities
            {
                SupportsStoredProcedures = true,
                SupportsOutputParameters = true
            }
        }, SqlExecutionMode.GeneratedOnly);
        using var query = new ProfileGateQuery(services, CreateOptions(connection.Object));
        var source = new StrictMapSource();
        var map = new SqlParameterMap<StrictMapSource>().UseSource(source).Map("Value", item => item.Value);

        Assert.Throws<NotSupportedException>(() => query.Procedure("GetReport", map));
        Assert.Equal(0, source.ReadCount);
        connection.Verify(item => item.Open(), Times.Never);
        connection.Verify(item => item.CreateCommand(), Times.Never);
    }

    /// <summary>生成参数映射在构建过程描述时不触发对象读取。</summary>
    [Fact]
    public void ProcedureDescription_WhenGeneratedOnly_ShouldAcceptRegisteredObjectMapWithoutReadingIt()
    {
        var models = new RegisteredEntityModelMetadataProvider(new EntityModelMetadata(typeof(StrictMapSource),
            "source", null, new[]
            {
                EntityPropertyMetadata.CreateGenerated(nameof(StrictMapSource.Value), typeof(string), true, false,
                    generatedGetter: source => ((StrictMapSource)source).Value)
            }));
        var connection = CreateConnection();
        using var services = CreateServiceProvider(new SqlProviderProfile
        {
            Procedure = new SqlProviderProcedureCapabilities
            {
                SupportsStoredProcedures = true,
                SupportsOutputParameters = true
            }
        }, SqlExecutionMode.GeneratedOnly, models);
        using var query = new ProfileGateQuery(services, CreateOptions(connection.Object));
        var source = new StrictMapSource();
        var map = new SqlParameterMap<StrictMapSource>().UseSource(source).Map("Value", item => item.Value);

        Assert.NotNull(query.Procedure("GetReport", map));
        Assert.Equal(0, source.ReadCount);
        connection.Verify(item => item.Open(), Times.Never);
        connection.Verify(item => item.CreateCommand(), Times.Never);
    }

    /// <summary>文本计划的冻结快照不能抢先反射读取未登记的参数源。</summary>
    [Fact]
    public void PrepareTextPlan_WhenGeneratedOnly_ShouldRejectUnregisteredMapBeforeReadingIt()
    {
        var connection = CreateConnection();
        using var services = CreateServiceProvider(new SqlProviderProfile(), SqlExecutionMode.GeneratedOnly);
        using var query = new ProfileGateQuery(services, CreateOptions(connection.Object));
        var source = new StrictMapSource();
        var map = new SqlParameterMap<StrictMapSource>().UseSource(source).Map("Value", item => item.Value);

        Assert.Throws<NotSupportedException>(() => query.PrepareTextPlan("SELECT @Value", map));
        Assert.Equal(0, source.ReadCount);
        connection.Verify(item => item.CreateCommand(), Times.Never);
    }

    /// <summary>文本计划从静态读取器冻结完整 SQL 和本次参数。</summary>
    [Fact]
    public void PrepareTextPlan_WhenGeneratedOnly_ShouldSnapshotRegisteredMapWithGeneratedGetter()
    {
        var models = new RegisteredEntityModelMetadataProvider(new EntityModelMetadata(typeof(StrictMapSource),
            "source", null, new[]
            {
                EntityPropertyMetadata.CreateGenerated(nameof(StrictMapSource.Value), typeof(string), true, false,
                    generatedGetter: source => ((StrictMapSource)source).ReadGeneratedValue())
            }));
        var connection = CreateConnection();
        using var services = CreateServiceProvider(new SqlProviderProfile(), SqlExecutionMode.GeneratedOnly, models);
        using var query = new ProfileGateQuery(services, CreateOptions(connection.Object));
        var source = new StrictMapSource();
        var map = new SqlParameterMap<StrictMapSource>().UseSource(source).Map("Value", item => item.Value);

        var prepared = query.PrepareTextPlan("SELECT @Value", map);
        Assert.Equal("SELECT @Value", prepared.Sql);
        Assert.Equal("source", Assert.Single(Assert.IsAssignableFrom<IEnumerable<SqlParam>>(prepared.ParameterSource)).Value);
        Assert.Equal(1, source.ReadCount);
        Assert.Equal(1, source.GeneratedReads);
        connection.Verify(item => item.CreateCommand(), Times.Never);
    }

    /// <summary>文本计划按映射顺序读取本次值，不访问未使用属性或显式值属性。</summary>
    [Fact]
    public void PrepareTextPlan_WhenGeneratedOnly_ShouldReadOnlyMappedValuesInOrder()
    {
        var models = new RegisteredEntityModelMetadataProvider(new EntityModelMetadata(typeof(PlanMapSource),
            "source", null, new[]
            {
                EntityPropertyMetadata.CreateGenerated(nameof(PlanMapSource.Selected), typeof(int), true, false,
                    generatedGetter: source => ((PlanMapSource)source).Selected),
                EntityPropertyMetadata.CreateGenerated(nameof(PlanMapSource.Unrelated), typeof(int), true, false,
                    generatedGetter: source => ((PlanMapSource)source).Unrelated)
            }));
        var connection = CreateConnection();
        using var services = CreateServiceProvider(new SqlProviderProfile(), SqlExecutionMode.GeneratedOnly, models);
        using var query = new ProfileGateQuery(services, CreateOptions(connection.Object));
        var source = new PlanMapSource();
        var map = new SqlParameterMap<PlanMapSource>().UseSource(source)
            .Map("first", item => item.Selected).Map("second", item => item.Selected)
            .Add("fixed", item => item.Unrelated, 9);

        var prepared = query.PrepareTextPlan("SELECT @first, @second, @fixed", map);
        Assert.Equal("SELECT @first, @second, @fixed", prepared.Sql);
        var parameters = Assert.IsAssignableFrom<IEnumerable<SqlParam>>(prepared.ParameterSource).ToArray();
        Assert.Equal(new[] { "@first", "@second", "@fixed" }, parameters.Select(item => item.Name));
        Assert.Equal(new object[] { 1, 2, 9 }, parameters.Select(item => item.Value));
        Assert.Equal(2, source.Reads);
    }

    /// <summary>宿主禁用反射时，兼容模式的文本计划仍可使用已登记读取器。</summary>
    [Fact]
    public void PrepareTextPlan_WhenHostDisablesFallback_ShouldUseRegisteredGetter()
    {
        const string switchName = "Bing.Data.Sql.ReflectionFallbackEnabled";
        var previous = !AppContext.TryGetSwitch(switchName, out var enabled) || enabled;
        try
        {
            AppContext.SetSwitch(switchName, false);
            var models = new RegisteredEntityModelMetadataProvider(new EntityModelMetadata(typeof(StrictMapSource),
                "source", null, new[]
                {
                    EntityPropertyMetadata.CreateGenerated(nameof(StrictMapSource.Value), typeof(string), true, false,
                        generatedGetter: source => ((StrictMapSource)source).ReadGeneratedValue())
                }));
            var connection = CreateConnection();
            using var services = CreateServiceProvider(new SqlProviderProfile(), SqlExecutionMode.Compatible, models);
            using var query = new ProfileGateQuery(services, CreateOptions(connection.Object));
            var source = new StrictMapSource();
            var map = new SqlParameterMap<StrictMapSource>().UseSource(source).Map("Value", item => item.Value);

            var prepared = query.PrepareTextPlan("SELECT @Value", map);
            Assert.Equal("SELECT @Value", prepared.Sql);
            Assert.Equal("source", Assert.Single(Assert.IsAssignableFrom<IEnumerable<SqlParam>>(prepared.ParameterSource)).Value);
            Assert.Equal(1, source.GeneratedReads);
        }
        finally { AppContext.SetSwitch(switchName, previous); }
    }

    /// <summary>宿主禁用反射时，过程能力检查不提前读取已登记对象。</summary>
    [Fact]
    public void ProcedureDescription_WhenHostDisablesFallback_ShouldCheckRegisteredMapWithoutReading()
    {
        const string switchName = "Bing.Data.Sql.ReflectionFallbackEnabled";
        var previous = !AppContext.TryGetSwitch(switchName, out var enabled) || enabled;
        try
        {
            AppContext.SetSwitch(switchName, false);
            var models = new RegisteredEntityModelMetadataProvider(new EntityModelMetadata(typeof(StrictMapSource),
                "source", null, new[]
                {
                    EntityPropertyMetadata.CreateGenerated(nameof(StrictMapSource.Value), typeof(string), true, false,
                        generatedGetter: source => ((StrictMapSource)source).ReadGeneratedValue())
                }));
            var connection = CreateConnection();
            using var services = CreateServiceProvider(new SqlProviderProfile
            {
                Procedure = new SqlProviderProcedureCapabilities
                {
                    SupportsStoredProcedures = true, SupportsOutputParameters = true
                }
            }, SqlExecutionMode.Compatible, models);
            using var query = new ProfileGateQuery(services, CreateOptions(connection.Object));
            var source = new StrictMapSource();
            var map = new SqlParameterMap<StrictMapSource>().UseSource(source).Map("Value", item => item.Value);

            Assert.NotNull(query.Procedure("GetReport", map));
            Assert.Equal(0, source.ReadCount);
            Assert.Equal(0, source.GeneratedReads);
            connection.Verify(item => item.CreateCommand(), Times.Never);
        }
        finally { AppContext.SetSwitch(switchName, previous); }
    }

    /// <summary>静态映射的输出方向在读取对象前接受 Provider 能力校验。</summary>
    [Fact]
    public void ProcedureDescription_WhenGeneratedOnly_ShouldRejectRegisteredOutputBeforeReadingSource()
    {
        var models = new RegisteredEntityModelMetadataProvider(new EntityModelMetadata(typeof(StrictMapSource),
            "source", null, new[]
            {
                EntityPropertyMetadata.CreateGenerated(nameof(StrictMapSource.Value), typeof(string), true, false,
                    generatedGetter: source => ((StrictMapSource)source).ReadGeneratedValue())
            }));
        var connection = CreateConnection();
        using var services = CreateServiceProvider(new SqlProviderProfile
        {
            Procedure = new SqlProviderProcedureCapabilities
            {
                SupportsStoredProcedures = true,
                SupportsOutputParameters = false
            }
        }, SqlExecutionMode.GeneratedOnly, models);
        using var query = new ProfileGateQuery(services, CreateOptions(connection.Object));
        var source = new StrictMapSource();
        var map = new SqlParameterMap<StrictMapSource>().UseSource(source).AddOutput("Value", item => item.Value);

        var exception = Assert.Throws<NotSupportedException>(() => query.Procedure("GetReport", map));
        Assert.True(SqlCapabilityFailure.TryGetReason(exception, out var reason));
        Assert.Equal(SqlCapabilityFailureReason.ProviderImplementationGap, reason);
        Assert.Equal(0, source.ReadCount);
        Assert.Equal(0, source.GeneratedReads);
        connection.Verify(item => item.CreateCommand(), Times.Never);
    }

    private sealed class StrictMapSource
    {
        public int ReadCount { get; private set; }
        public int GeneratedReads { get; private set; }
        public string Value { get { ReadCount++; return "source"; } }
        public string ReadGeneratedValue() { GeneratedReads++; return Value; }
    }

    private sealed class PlanMapSource
    {
        public int Reads;
        public int Selected => ++Reads;
        public int Unrelated => throw new InvalidOperationException("unmapped getter must not run");
    }

}
