using System;
using System.Threading.Tasks;
using Eolent.Kernel.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Eolent.Payments.DataContract;

/// <summary>A save that the database refuses: a check or a key violation is a <see cref="DbUpdateException"/>, a unique index (or the key) is the typed <see cref="UniqueViolationException"/>. The same helper as the kernel's data contract, which is not published.</summary>
public static class Rejects
{
    /// <summary>Runs <paramref name="save"/> and asserts that the database refused it; returns the exception.</summary>
    public static async Task<Exception> SaveAsync(Func<Task> save)
    {
        ArgumentNullException.ThrowIfNull(save);
        var error = await Assert.ThrowsAnyAsync<Exception>(save);
        Assert.True(error is DbUpdateException or UniqueViolationException, $"expected a refused save, got {error.GetType().Name}: {error.Message}");
        return error;
    }
}
