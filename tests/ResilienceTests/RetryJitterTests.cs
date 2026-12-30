namespace Laminar.Tests;

public sealed class RetryJitterTests
{
    [Theory]
    [InlineData(0L)]
    [InlineData(30000L)]
    [InlineData(100000L)]
    public async Task Apply_FullJitterIncludesZeroAndBackoffUpperBound(long sample)
    {
        // Arrange
        var clock = new RecordingTimeProvider();
        var random = new SequenceRandom(sample);
        int calls = 0;
        var operation = new RetryResilience(new()
        {
            MaxRetries = 1,
            Delay = TimeSpan.FromMilliseconds(10),
            UseJitter = true,
            RandomSource = random,
            TimeProvider = clock,
        }).Apply<object>(_ => ++calls == 1
            ? throw new InvalidOperationException("transient") : ValueTask.FromResult(Sentinel));
        // Act
        var pending = operation(default).AsTask();
        if (sample > 0)
        {
            // Assert
            Assert.Equal(TimeSpan.FromTicks(sample), await clock.Registered());
            // Act
            clock.Advance(TimeSpan.FromTicks(sample - 1));
            // Assert
            Assert.Equal(1, Volatile.Read(ref calls));
            Assert.False(pending.IsCompleted);
            // Act
            clock.Advance(TimeSpan.FromTicks(1));
        }
        // Assert
        Assert.Same(Sentinel, await pending.Guard());
        Assert.Equal(2, calls);
        Assert.Equal([100001L], random.Bounds);
        Assert.Equal(sample == 0 ? 0 : 1, clock.Created);
        Assert.Equal(clock.Created, clock.Disposed);
    }

    [Fact]
    public async Task Apply_JitterSamplesAfterBackoffIsCappedWithoutOverflow()
    {
        // Arrange
        var maximum = TimeSpan.FromMilliseconds(uint.MaxValue - 1L);
        var clock = new RecordingTimeProvider();
        var random = new SequenceRandom(10000, maximum.Ticks, 0);
        int calls = 0;
        var operation = new RetryResilience(new()
        {
            Delay = TimeSpan.FromMilliseconds(1),
            BackoffFactor = double.MaxValue,
            UseJitter = true,
            RandomSource = random,
            TimeProvider = clock,
        }).Apply<object>(_ => ++calls < 4
            ? throw new InvalidOperationException("transient") : ValueTask.FromResult(Sentinel));
        // Act
        var pending = operation(default).AsTask();
        // Assert
        Assert.Equal(TimeSpan.FromMilliseconds(1), await clock.Registered());
        // Act
        clock.Advance(TimeSpan.FromMilliseconds(1));
        // Assert
        Assert.Equal(maximum, await clock.Registered());
        // Act
        clock.Advance(maximum);
        // Assert
        Assert.Same(Sentinel, await pending.Guard());
        Assert.Equal([10001L, maximum.Ticks + 1, maximum.Ticks + 1], random.Bounds);
        Assert.Equal(4, calls);
        Assert.Equal(2, clock.Created);
        Assert.Equal(2, clock.Disposed);
    }

    [Theory]
    [InlineData(false, 10)]
    [InlineData(true, 0)]
    public async Task Apply_DisabledJitterOrZeroDelayDoesNotSample(bool useJitter, int milliseconds)
    {
        // Arrange
        var clock = new RecordingTimeProvider();
        var random = new SequenceRandom();
        int calls = 0;
        var operation = new RetryResilience(new()
        {
            MaxRetries = 2,
            Delay = TimeSpan.FromMilliseconds(milliseconds),
            BackoffFactor = 2,
            UseJitter = useJitter,
            RandomSource = random,
            TimeProvider = clock,
        }).Apply<object>(_ => ++calls < 3
            ? throw new InvalidOperationException("transient") : ValueTask.FromResult(Sentinel));
        // Act
        var pending = operation(default).AsTask();
        if (milliseconds > 0)
        {
            foreach (int delay in new[] { milliseconds, milliseconds * 2 })
            {
                // Assert
                Assert.Equal(TimeSpan.FromMilliseconds(delay), await clock.Registered());
                // Act
                clock.Advance(TimeSpan.FromMilliseconds(delay));
            }
        }
        // Assert
        Assert.Same(Sentinel, await pending.Guard());
        Assert.Equal(3, calls);
        Assert.Empty(random.Bounds);
        Assert.Equal(milliseconds == 0 ? 0 : 2, clock.Created);
    }

    [Theory]
    [InlineData(0, true, false)]
    [InlineData(3, false, false)]
    [InlineData(3, true, true)]
    public async Task Apply_IneligibleFailureDoesNotSample(int retries, bool handled, bool cancel)
    {
        // Arrange
        var clock = new RecordingTimeProvider();
        var random = new SequenceRandom();
        using var caller = new CancellationTokenSource();
        var expected = new InvalidOperationException("not retried");
        int calls = 0;
        var operation = new RetryResilience(new()
        {
            MaxRetries = retries,
            Delay = Period,
            UseJitter = true,
            RandomSource = random,
            ShouldHandle = _ => handled,
            TimeProvider = clock,
        }).Apply<object>(_ =>
        {
            calls++;
            if (cancel)
            {
                caller.Cancel();
            }
            throw expected;
        });
        // Act
        var actual = await Assert.ThrowsAsync<InvalidOperationException>(
            async () => await operation(caller.Token).Guard());
        // Assert
        Assert.Same(expected, actual);
        Assert.Equal(1, calls);
        Assert.Empty(random.Bounds);
        Assert.Equal(0, clock.Created);
    }

    [Fact]
    public async Task Apply_CancellationDuringJitterDelayDisposesTimerAndStopsSampling()
    {
        // Arrange
        var clock = new RecordingTimeProvider();
        var random = new SequenceRandom(Period.Ticks / 2);
        using var caller = new CancellationTokenSource();
        int calls = 0;
        var operation = new RetryResilience(new()
        {
            Delay = Period,
            UseJitter = true,
            RandomSource = random,
            TimeProvider = clock,
        }).Apply<object>(_ =>
        {
            calls++;
            throw new InvalidOperationException("transient");
        });
        // Act
        var pending = operation(caller.Token).AsTask();
        // Assert
        Assert.Equal(Period / 2, await clock.Registered());
        // Act
        caller.Cancel();
        var exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            async () => await pending.Guard());
        clock.Advance(Period);
        // Assert
        Assert.Equal(caller.Token, exception.CancellationToken);
        Assert.Equal(1, calls);
        Assert.Equal([Period.Ticks + 1], random.Bounds);
        Assert.Equal(1, clock.Disposed);
    }

    [Fact]
    public async Task Apply_EachInvocationResetsBackoffAndSamplesAgain()
    {
        // Arrange
        var clock = new RecordingTimeProvider();
        var random = new SequenceRandom(10000, 20000, 30000, 40000);
        int calls = 0;
        var operation = new RetryResilience(new()
        {
            MaxRetries = 2,
            Delay = TimeSpan.FromMilliseconds(10),
            BackoffFactor = 2,
            UseJitter = true,
            RandomSource = random,
            TimeProvider = clock,
        }).Apply<object>(_ => ++calls % 3 != 0
            ? throw new InvalidOperationException("transient") : ValueTask.FromResult(Sentinel));
        for (int invocation = 0; invocation < 2; invocation++)
        {
            // Act
            var pending = operation(default).AsTask();
            for (int retry = 1; retry <= 2; retry++)
            {
                var delay = TimeSpan.FromMilliseconds(invocation * 2 + retry);
                // Assert
                Assert.Equal(delay, await clock.Registered());
                // Act
                clock.Advance(delay);
            }
            // Assert
            Assert.Same(Sentinel, await pending.Guard());
        }
        Assert.Equal([100001L, 200001L, 100001L, 200001L], random.Bounds);
        Assert.Equal(6, calls);
        Assert.Equal(4, clock.Disposed);
    }

    [Fact]
    public async Task Apply_ExhaustedBudgetDoesNotSampleForFinalFailure()
    {
        // Arrange
        var clock = new RecordingTimeProvider();
        var random = new SequenceRandom(10000, 20000);
        var expected = new InvalidOperationException("exhausted");
        int calls = 0;
        var operation = new RetryResilience(new()
        {
            MaxRetries = 2,
            Delay = TimeSpan.FromMilliseconds(10),
            BackoffFactor = 2,
            UseJitter = true,
            RandomSource = random,
            TimeProvider = clock,
        }).Apply<object>(_ =>
        {
            calls++;
            throw expected;
        });
        // Act
        var pending = operation(default).AsTask();
        foreach (int milliseconds in new[] { 1, 2 })
        {
            // Assert
            Assert.Equal(TimeSpan.FromMilliseconds(milliseconds), await clock.Registered());
            // Act
            clock.Advance(TimeSpan.FromMilliseconds(milliseconds));
        }
        var actual = await Assert.ThrowsAsync<InvalidOperationException>(async () => await pending.Guard());
        // Assert
        Assert.Same(expected, actual);
        Assert.Equal(3, calls);
        Assert.Equal([100001L, 200001L], random.Bounds);
        Assert.Equal(2, clock.Disposed);
    }

    [Fact]
    public void Constructor_NullRandomSourceIsRejected()
    {
        // Arrange
        var options = new RetryOptions { RandomSource = null! };
        // Act
        var exception = Assert.Throws<ArgumentNullException>(() => new RetryResilience(options));
        // Assert
        Assert.Equal("options.RandomSource", exception.ParamName);
    }

    private sealed class SequenceRandom : Random
    {
        private readonly Queue<long> samples;
        internal List<long> Bounds { get; } = [];

        internal SequenceRandom(params long[] samples)
        {
            this.samples = new(samples);
        }

        public override long NextInt64(long maxValue)
        {
            Bounds.Add(maxValue);
            long sample = samples.Dequeue();
            Assert.InRange(sample, 0, maxValue - 1);
            return sample;
        }
    }
}
