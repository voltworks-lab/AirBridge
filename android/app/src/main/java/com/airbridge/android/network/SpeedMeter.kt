package com.airbridge.android.network

/**
 * Rolling-window transfer speed. A cumulative average hides the real rate during
 * ramp-up and after hiccups; this reports what is happening right now.
 */
class SpeedMeter(private val windowMs: Long = 2000) {

    private data class Sample(val timeNs: Long, val bytes: Long)

    private val samples = ArrayDeque<Sample>()
    private var totalBytes = 0L
    private var smoothed = 0.0

    @Synchronized
    fun add(bytes: Long, nowNs: Long = System.nanoTime()): Double {
        totalBytes += bytes
        samples.addLast(Sample(nowNs, totalBytes))
        while (samples.size > 2 && nowNs - samples.first().timeNs > windowMs * 1_000_000) {
            samples.removeFirst()
        }
        val first = samples.first()
        val secs = (nowNs - first.timeNs) / 1e9
        val raw = if (secs > 0.05) ((totalBytes - first.bytes) / 1_048_576.0) / secs else 0.0
        // Light smoothing so the number stays readable without hiding real changes.
        smoothed = if (smoothed <= 0.0) raw else smoothed * 0.65 + raw * 0.35
        return smoothed
    }
}
