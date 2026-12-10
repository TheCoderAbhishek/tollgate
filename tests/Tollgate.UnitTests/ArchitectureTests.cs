using NetArchTest.Rules;
using Tollgate.Core.Keys;
using Tollgate.Infrastructure.Data;

namespace Tollgate.UnitTests;

/// <summary>The layering of the solution: the domain knows nothing about storage or hosting.</summary>
public class ArchitectureTests
{
    [Theory]
    [InlineData("Tollgate.Infrastructure")]
    [InlineData("Tollgate.Gateway")]
    [InlineData("Microsoft.EntityFrameworkCore")]
    [InlineData("Microsoft.AspNetCore")]
    [InlineData("Npgsql")]
    public void Core_does_not_depend_on(string dependency)
    {
        var result = Types.InAssembly(typeof(VirtualKeySecret).Assembly).ShouldNot().HaveDependencyOn(dependency).GetResult();
        Assert.True(result.IsSuccessful, string.Join(", ", result.FailingTypeNames ?? []));
    }

    [Theory]
    [InlineData("Tollgate.Gateway")]
    [InlineData("Microsoft.AspNetCore.Http")]
    public void Infrastructure_does_not_depend_on(string dependency)
    {
        var result = Types.InAssembly(typeof(TollgateDbContext).Assembly).ShouldNot().HaveDependencyOn(dependency).GetResult();
        Assert.True(result.IsSuccessful, string.Join(", ", result.FailingTypeNames ?? []));
    }
}

/// <summary>The proxy modules depend on the domain only; storage is reached through interfaces implemented in Infrastructure.</summary>
public class ProxyModuleArchitectureTests
{
    [Theory]
    [InlineData("Tollgate.Infrastructure")]
    [InlineData("Tollgate.Gateway")]
    [InlineData("Microsoft.EntityFrameworkCore")]
    [InlineData("Npgsql")]
    public void Admission_routing_accounting_and_guardrails_do_not_depend_on(string dependency)
    {
        foreach (var assembly in new[] { typeof(Tollgate.Admission.PolicyCache).Assembly, typeof(Tollgate.Routing.Forwarder).Assembly,
                     typeof(Tollgate.Accounting.LedgerWriter).Assembly, typeof(Tollgate.Guardrails.GuardrailPipeline).Assembly })
        {
            var result = Types.InAssembly(assembly).ShouldNot().HaveDependencyOn(dependency).GetResult();
            Assert.True(result.IsSuccessful, string.Join(", ", result.FailingTypeNames ?? []));
        }
    }

    [Fact]
    public void Routing_does_not_depend_on_admission()
    {
        var result = Types.InAssembly(typeof(Tollgate.Routing.Forwarder).Assembly).ShouldNot().HaveDependencyOn("Tollgate.Admission").GetResult();
        Assert.True(result.IsSuccessful);
    }

    [Theory]
    [InlineData("Tollgate.Admission")]
    [InlineData("Tollgate.Routing")]
    public void Accounting_does_not_depend_on(string dependency)
    {
        var result = Types.InAssembly(typeof(Tollgate.Accounting.LedgerWriter).Assembly).ShouldNot().HaveDependencyOn(dependency).GetResult();
        Assert.True(result.IsSuccessful);
    }

    [Theory]
    [InlineData("Tollgate.Admission")]
    [InlineData("Tollgate.Routing")]
    [InlineData("Tollgate.Accounting")]
    public void Guardrails_do_not_depend_on(string dependency)
    {
        var result = Types.InAssembly(typeof(Tollgate.Guardrails.GuardrailPipeline).Assembly).ShouldNot().HaveDependencyOn(dependency).GetResult();
        Assert.True(result.IsSuccessful, string.Join(", ", result.FailingTypeNames ?? []));
    }
}
