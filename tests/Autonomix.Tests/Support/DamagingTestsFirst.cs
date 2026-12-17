using Xunit.Abstractions;
using Xunit.Sdk;

namespace Autonomix.Tests.Support;

/// <summary>
/// Runs tests whose name starts with "Damaged_" before the others in a class. xUnit's default order is stable but arbitrary, so a test that
/// damaged a database shared with the rest of its class only failed its neighbours on some orders. This makes that order the one that runs,
/// so such a test has to use a database of its own.
/// </summary>
public sealed class DamagingTestsFirst : ITestCaseOrderer
{
    public IEnumerable<TTestCase> OrderTestCases<TTestCase>(IEnumerable<TTestCase> testCases) where TTestCase : ITestCase =>
        testCases.OrderBy(t => t.TestMethod.Method.Name.StartsWith("Damaged_", StringComparison.Ordinal) ? 0 : 1)
                 .ThenBy(t => t.TestMethod.Method.Name, StringComparer.Ordinal);
}
