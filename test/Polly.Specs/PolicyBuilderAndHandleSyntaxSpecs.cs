namespace Polly.Specs;

public static class PolicyBuilderAndHandleSyntaxSpecs
{
    [Fact]
    public static void Policy_builders_should_support_object_members()
    {
        PolicyBuilder builder = Policy.Handle<InvalidOperationException>();
        PolicyBuilder<ResultPrimitive> genericBuilder = Policy.HandleResult(ResultPrimitive.Fault);

        builder.ToString().ShouldBe(typeof(PolicyBuilder).ToString());
        builder.Equals(null).ShouldBeFalse();
        builder.GetHashCode();
        builder.GetType().ShouldBe(typeof(PolicyBuilder));

        genericBuilder.ToString().ShouldBe(typeof(PolicyBuilder<ResultPrimitive>).ToString());
        genericBuilder.Equals(null).ShouldBeFalse();
        genericBuilder.GetHashCode();
        genericBuilder.GetType().ShouldBe(typeof(PolicyBuilder<ResultPrimitive>));
    }

    [Fact]
    public static void Generic_handle_overloads_should_match_direct_and_inner_exceptions()
    {
        var handled = Policy<ResultPrimitive>
            .Handle<InvalidOperationException>(exception => exception.Message == "handled")
            .Retry();

        Should.Throw<InvalidOperationException>(() => handled.Execute(() => throw new InvalidOperationException("handled")));

        var handledInner = Policy<ResultPrimitive>
            .HandleInner<InvalidOperationException>(exception => exception.Message == "inner")
            .Retry();

        Should.Throw<InvalidOperationException>(() => handledInner.Execute(() => throw new AggregateException(new InvalidOperationException("inner"))))
            .Message.ShouldBe("inner");
    }

    [Fact]
    public static void Generic_handle_with_predicate_should_only_handle_matching_exceptions()
    {
        var policy = Policy<ResultPrimitive>
            .Handle<InvalidOperationException>(exception => exception.Message == "handled")
            .Retry();

        Attempts(policy, new InvalidOperationException("handled")).ShouldBe(2);
        Attempts(policy, new InvalidOperationException("other")).ShouldBe(1);
    }

    [Fact]
    public static void Generic_handle_inner_should_only_handle_matching_inner_exceptions()
    {
        var policy = Policy<ResultPrimitive>
            .HandleInner<InvalidOperationException>()
            .Retry();

        Attempts(policy, new ArgumentException("outer", new InvalidOperationException("inner"))).ShouldBe(2);
        Attempts(policy, new ArgumentException("outer", new DivideByZeroException("inner"))).ShouldBe(1);
    }

    [Fact]
    public static void Or_inner_should_only_handle_matching_inner_exceptions()
    {
        var policy = Policy
            .Handle<NotSupportedException>()
            .OrInner<InvalidOperationException>()
            .Retry();

        Attempts(policy, new ArgumentException("outer", new InvalidOperationException("inner"))).ShouldBe(2);
        Attempts(policy, new ArgumentException("outer", new DivideByZeroException("inner"))).ShouldBe(1);
    }

    [Fact]
    public static void Generic_or_inner_should_only_handle_matching_inner_exceptions()
    {
        var policy = Policy<ResultPrimitive>
            .Handle<NotSupportedException>()
            .OrInner<InvalidOperationException>()
            .Retry();

        Attempts(policy, new ArgumentException("outer", new InvalidOperationException("inner"))).ShouldBe(2);
        Attempts(policy, new ArgumentException("outer", new DivideByZeroException("inner"))).ShouldBe(1);
    }

    private static int Attempts(ISyncPolicy policy, Exception exception)
    {
        int attempts = 0;

        Should.Throw<Exception>(() => policy.Execute(() =>
        {
            attempts++;
            throw exception;
        }));

        return attempts;
    }

    private static int Attempts(ISyncPolicy<ResultPrimitive> policy, Exception exception)
    {
        int attempts = 0;

        Should.Throw<Exception>(() => policy.Execute(() =>
        {
            attempts++;
            throw exception;
        }));

        return attempts;
    }
}
