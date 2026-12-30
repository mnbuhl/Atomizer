using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Atomizer.EntityFrameworkCore;

/// <summary>
/// Maps a <see cref="DateTimeOffset"/> to a UTC <see cref="DateTime"/> database value.
/// </summary>
public sealed class UtcDateTimeOffsetConverter()
    : ValueConverter<DateTimeOffset, DateTime>(
        value => value.UtcDateTime,
        value => new DateTimeOffset(DateTime.SpecifyKind(value, DateTimeKind.Utc))
    );
