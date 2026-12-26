using System.Runtime.InteropServices;
using Xunit;

namespace Virex.NET.Contracts.Tests;

public sealed class SupportedRuntimeTests
{
    [Fact]
    public void TestsRunOnTheSupportedDotNetMajor() =>
        Assert.StartsWith(".NET 10.", RuntimeInformation.FrameworkDescription, StringComparison.Ordinal);
}
