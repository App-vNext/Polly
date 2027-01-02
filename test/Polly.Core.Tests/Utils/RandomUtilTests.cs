using Polly.Utils;

namespace Polly.Core.Tests.Utils;

public class RandomUtilTests
{
    [Fact]
    public void NextDouble_Ok() => Should.NotThrow(RandomUtil.NextDouble);

    [Fact]
    public void Next_Ok()
    {
        var values = Enumerable.Range(0, 100).Select(_ => RandomUtil.Next(10)).ToList();

        values.ShouldAllBe(value => value >= 0 && value < 10);
        values.Distinct().Count().ShouldBeGreaterThan(1);
    }
}
