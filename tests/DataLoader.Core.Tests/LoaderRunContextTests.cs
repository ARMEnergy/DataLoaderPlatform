using DataLoader.Core.Abstractions;
using Xunit;

namespace DataLoader.Core.Tests;

public class LoaderRunContextTests
{
    // MISO runs its pipelines under its own linked token: the copy must keep EVERY other property, including any
    // added later (IsOnDemandRequest was nearly dropped this way).
    [Fact]
    public void WithCancellationToken_KeepsEveryOtherProperty()
    {
        using var deadline = new CancellationTokenSource();
        using var original = new CancellationTokenSource();
        using var linked = new CancellationTokenSource();
        var context = new LoaderRunContext
        {
            RunId = Guid.NewGuid(),
            StartedAtUtc = new DateTime(2026, 11, 29, 12, 0, 0, DateTimeKind.Utc),
            ScheduledAt = new DateTimeOffset(2026, 11, 29, 5, 0, 0, TimeSpan.FromHours(-6)),
            IsOnDemandRequest = true,
            DateFrom = new DateTime(2026, 11, 1),
            DateTo = new DateTime(2026, 11, 28),
            RunDeadlineToken = deadline.Token,
            CancellationToken = original.Token,
        };

        var copy = context.WithCancellationToken(linked.Token);

        Assert.Equal(linked.Token, copy.CancellationToken);
        var properties = typeof(LoaderRunContext).GetProperties()
            .Where(p => p.CanWrite && p.Name != nameof(LoaderRunContext.CancellationToken)).ToList();
        Assert.Contains(properties, p => p.Name == nameof(LoaderRunContext.IsOnDemandRequest));
        foreach (var p in properties)
        {
            var value = p.GetValue(context);
            var isDefault = value is null || (p.PropertyType.IsValueType && value.Equals(Activator.CreateInstance(p.PropertyType)));
            Assert.False(isDefault, $"{p.Name}: give it a non-default value in this test, or the copy check proves nothing");
            Assert.Equal(value, p.GetValue(copy));
        }
    }
}
