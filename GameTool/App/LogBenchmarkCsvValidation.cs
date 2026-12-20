using System;
using System.Globalization;

namespace Game.Tool;

/// <summary>GT45: Validate GT39 benchmark accounting before statistical comparisons.</summary>
internal static class LogBenchmarkCsvValidation
{
    internal static void Validate(string[] cells)
    {
        if (cells.Length != 11 || cells[0] != "Completed")
            throw new FormatException("완료된 GT39 측정 결과가 아닙니다.");
        int rate = int.Parse(cells[1], NumberStyles.Integer, CultureInfo.InvariantCulture);
        int seconds = int.Parse(cells[2], NumberStyles.Integer, CultureInfo.InvariantCulture);
        double elapsed = double.Parse(cells[3], NumberStyles.Float, CultureInfo.InvariantCulture);
        long received = ParseLong(cells[4]);
        long displayed = ParseLong(cells[5]);
        long pending = ParseLong(cells[6]);
        long dropped = ParseLong(cells[7]);
        long peakPending = ParseLong(cells[8]);
        long startMemory = ParseLong(cells[9]);
        long peakMemory = ParseLong(cells[10]);
        if ((rate != 1000 && rate != 5000 && rate != 10000) || seconds < 2 || seconds > 60 || elapsed <= 0 || double.IsNaN(elapsed) || double.IsInfinity(elapsed) ||
            received < 0 || displayed < 0 || pending < 0 || dropped < 0 || peakPending < 0 ||
            startMemory < 0 || peakMemory < 0 || peakMemory < startMemory || pending > peakPending ||
            received < displayed || received < dropped || received < pending ||
            received - displayed < dropped || received - displayed - dropped != pending ||
            peakPending > 12000 ||
            received != (long)rate * seconds ||
            // GT39 captures a peak queue length at each UI sample; peak must not
            // exceed the number of received lines.
            peakPending > received)
            throw new FormatException("GT39 측정값의 범위 또는 로그 수신·출력·생략 합계가 올바르지 않습니다.");
        // Incomplete UI drain makes throughput and memory comparisons unreliable.
        if (pending != 0)
            throw new FormatException("화면 출력 대기열이 남은 측정은 비교할 수 없습니다.");
        // After a completed flush, all received lines must be either displayed or
        // explicitly dropped. Subtraction avoids arithmetic overflow on hostile CSV.
        if (received - displayed != dropped)
            throw new FormatException("출력과 생략 로그의 합계가 수신 로그와 다릅니다.");
    }

    private static long ParseLong(string value) =>
        long.Parse(value, NumberStyles.Integer, CultureInfo.InvariantCulture);
}
