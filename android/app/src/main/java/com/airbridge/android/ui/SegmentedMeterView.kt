package com.airbridge.android.ui

import android.content.Context
import android.graphics.Canvas
import android.graphics.Paint
import android.graphics.RectF
import android.os.Handler
import android.os.Looper
import android.util.AttributeSet
import androidx.core.content.ContextCompat
import com.airbridge.android.R
import com.google.android.material.progressindicator.LinearProgressIndicator

/**
 * Segmented transfer meter drawn on a single canvas: ~3dp wide segments,
 * 1.5dp corner radius, 2dp gaps. Completed segments are white; the leading
 * segments flash in the AirBridge accent while data is arriving.
 *
 * Extends LinearProgressIndicator so every existing `progress` call site keeps
 * working unchanged. The highlight animation is capped at 30 FPS and is fully
 * stopped when the meter goes idle, so it costs nothing at rest.
 */
class SegmentedMeterView @JvmOverloads constructor(
    context: Context,
    attrs: AttributeSet? = null,
    defStyleAttr: Int = 0
) : LinearProgressIndicator(context, attrs, defStyleAttr) {

    private val segmentPaint = Paint(Paint.ANTI_ALIAS_FLAG)
    private val rect = RectF()

    private val completedColor = ContextCompat.getColor(context, R.color.text_primary)
    private val accentColor = ContextCompat.getColor(context, R.color.accent_red)

    private val handler = Handler(Looper.getMainLooper())
    private var highlightStartedAt = 0L
    private var highlightRunning = false

    private val segWidth = dp(3f)
    private val segGap = dp(2f)
    private val segRadius = dp(1.5f)

    private val tick = object : Runnable {
        override fun run() {
            val elapsed = System.currentTimeMillis() - highlightStartedAt
            if (elapsed > HIGHLIGHT_MS || !isAttachedToWindow) {
                stopHighlight()
                invalidate()
                return
            }
            invalidate()
            handler.postDelayed(this, FRAME_MS)
        }
    }

    override fun setProgress(progress: Int) {
        val changed = progress != this.progress
        super.setProgress(progress)
        if (changed) startHighlight()
    }

    /** Leading segments glow briefly on every progress update, then settle. */
    private fun startHighlight() {
        highlightStartedAt = System.currentTimeMillis()
        if (!highlightRunning) {
            highlightRunning = true
            handler.postDelayed(tick, FRAME_MS)
        }
    }

    private fun stopHighlight() {
        highlightRunning = false
        handler.removeCallbacks(tick)
    }

    override fun onDetachedFromWindow() {
        stopHighlight()
        super.onDetachedFromWindow()
    }

    override fun onDraw(canvas: Canvas) {
        val w = width - paddingLeft - paddingRight
        val h = height - paddingTop - paddingBottom
        if (w <= 0 || h <= 0) return

        val stride = segWidth + segGap
        val count = ((w + segGap) / stride).toInt().coerceAtLeast(1)
        val used = count * stride - segGap
        val startX = paddingLeft + (w - used) / 2f
        val segHeight = h.toFloat().coerceAtMost(dp(8f))
        val top = paddingTop + (h - segHeight) / 2f

        val max = max.coerceAtLeast(1)
        val filled = ((progress.toFloat() / max) * count + 0.999f).toInt().coerceIn(0, count)

        // Leading segments of an in-flight transfer flash in the accent color.
        val elapsed = System.currentTimeMillis() - highlightStartedAt
        val flashing = highlightRunning && elapsed <= HIGHLIGHT_MS
        val flashCount = if (flashing) minOf(6, filled) else 0
        val phase = if (flashing) ((elapsed % 400L) / 400f) else 0f
        val flashAlpha = 0.55f + 0.45f * (1f - kotlin.math.abs(phase * 2f - 1f))

        for (i in 0 until filled) {
            val isFlashing = i >= filled - flashCount
            segmentPaint.color = if (isFlashing) {
                accentColor
            } else completedColor
            segmentPaint.alpha = if (isFlashing) (255 * flashAlpha).toInt() else 255
            val left = startX + i * stride
            rect.set(left, top, left + segWidth, top + segHeight)
            canvas.drawRoundRect(rect, segRadius, segRadius, segmentPaint)
        }
        segmentPaint.alpha = 255
    }

    private fun dp(value: Float): Float = value * resources.displayMetrics.density

    private companion object {
        const val FRAME_MS = 33L      // <= 30 FPS
        const val HIGHLIGHT_MS = 1200L
    }
}
