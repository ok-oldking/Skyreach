using Skyreach.Core.Voice;

namespace Skyreach.Tests;

public class LeasedCacheTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    private sealed class Model : IDisposable
    {
        public int Disposed;
        public void Dispose() => Interlocked.Increment(ref Disposed);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ALongUseBlocksNeitherAnotherUseNorRemovalAndIsNeverDisposedEarly(bool dispose)
    {
        var cache = new LeasedCache<Model>();
        var loads = 0;
        Model Load() { loads++; return new Model(); }
        using var release = new ManualResetEventSlim();
        var started = new TaskCompletionSource<Model>(TaskCreationOptions.RunContinuationsAsynchronously);
        var caption = Task.Run(() => cache.Use("m", Load, m => { started.SetResult(m); return release.Wait(Timeout); }));
        var model = await started.Task.WaitAsync(Timeout);
        try
        {
            // Dictation shares the loaded model while the caption is still decoding.
            Assert.Same(model, await Task.Run(() => cache.Use("m", Load, m => m)).WaitAsync(Timeout));
            Assert.Equal(1, loads);
            await Task.Run(() => { if (dispose) cache.Dispose(); else cache.Remove("m"); }).WaitAsync(Timeout);
            Assert.Equal(0, model.Disposed);
            if (dispose) Assert.Throws<ObjectDisposedException>(() => cache.Use("m", Load, m => m));
            else Assert.NotSame(model, cache.Use("m", Load, m => m));
        }
        finally { release.Set(); }
        Assert.True(await caption.WaitAsync(Timeout));
        Assert.Equal(1, model.Disposed);
    }

    [Fact]
    public void AFailedLoadCanBeRetriedAndIdleModelsAreDisposedOnce()
    {
        var cache = new LeasedCache<Model>();
        Assert.Throws<IOException>(() => cache.Use("m", () => throw new IOException(), m => m));
        var model = cache.Use("m", () => new Model(), m => m);
        cache.Remove("m");
        cache.Remove("m");
        cache.Dispose();
        Assert.Equal(1, model.Disposed);
    }
}
