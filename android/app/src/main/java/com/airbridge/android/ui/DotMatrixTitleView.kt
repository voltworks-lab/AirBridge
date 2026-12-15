package com.airbridge.android.ui

import android.content.Context
import android.graphics.Canvas
import android.graphics.Paint
import android.util.AttributeSet
import android.view.View
import androidx.core.content.ContextCompat
import com.airbridge.android.R

/**
 * Dot-matrix display title used for the AIRBRIDGE wordmark.
 *
 * Each character is stamped from a tiny 5x7 dot glyph, so no external font is
 * needed and the result matches the AirBridge dot-matrix identity exactly.
 * The view is static: it only redraws when its text or size changes, which keeps
 * idle CPU at zero.
 */
class DotMatrixTitleView @JvmOverloads constructor(
    context: Context,
    attrs: AttributeSet? = null,
    defStyleAttr: Int = 0
) : View(context, attrs, defStyleAttr) {

    private companion object {
        const val ROWS = 7
        const val GAP_RATIO = 1.0f // gap between dots equals one dot diameter

        // 5x7 glyphs. '1' = lit dot.
        val GLYPHS: Map<Char, IntArray> = mapOf(
            'A' to intArrayOf(
                0b01110, 0b10001, 0b10001, 0b11111, 0b10001, 0b10001, 0b10001),
            'B' to intArrayOf(
                0b11110, 0b10001, 0b10001, 0b11110, 0b10001, 0b10001, 0b11110),
            'C' to intArrayOf(
                0b01111, 0b10000, 0b10000, 0b10000, 0b10000, 0b10000, 0b01111),
            'D' to intArrayOf(
                0b11110, 0b10001, 0b10001, 0b10001, 0b10001, 0b10001, 0b11110),
            'E' to intArrayOf(
                0b11111, 0b10000, 0b10000, 0b11110, 0b10000, 0b10000, 0b11111),
            'F' to intArrayOf(
                0b11111, 0b10000, 0b10000, 0b11110, 0b10000, 0b10000, 0b10000),
            'G' to intArrayOf(
                0b01110, 0b10001, 0b10000, 0b10111, 0b10001, 0b10001, 0b01110),
            'H' to intArrayOf(
                0b10001, 0b10001, 0b10001, 0b11111, 0b10001, 0b10001, 0b10001),
            'I' to intArrayOf(
                0b11111, 0b00100, 0b00100, 0b00100, 0b00100, 0b00100, 0b11111),
            'J' to intArrayOf(
                0b00111, 0b00010, 0b00010, 0b00010, 0b00010, 0b10010, 0b01100),
            'K' to intArrayOf(
                0b10001, 0b10010, 0b10100, 0b11000, 0b10100, 0b10010, 0b10001),
            'L' to intArrayOf(
                0b10000, 0b10000, 0b10000, 0b10000, 0b10000, 0b10000, 0b11111),
            'M' to intArrayOf(
                0b10001, 0b11011, 0b10101, 0b10101, 0b10001, 0b10001, 0b10001),
            'N' to intArrayOf(
                0b10001, 0b11001, 0b10101, 0b10011, 0b10001, 0b10001, 0b10001),
            'O' to intArrayOf(
                0b01110, 0b10001, 0b10001, 0b10001, 0b10001, 0b10001, 0b01110),
            'P' to intArrayOf(
                0b11110, 0b10001, 0b10001, 0b11110, 0b10000, 0b10000, 0b10000),
            'Q' to intArrayOf(
                0b01110, 0b10001, 0b10001, 0b10001, 0b10101, 0b10010, 0b01101),
            'R' to intArrayOf(
                0b11110, 0b10001, 0b10001, 0b11110, 0b10100, 0b10010, 0b10001),
            'S' to intArrayOf(
                0b01111, 0b10000, 0b10000, 0b01110, 0b00001, 0b00001, 0b11110),
            'T' to intArrayOf(
                0b11111, 0b00100, 0b00100, 0b00100, 0b00100, 0b00100, 0b00100),
            'U' to intArrayOf(
                0b10001, 0b10001, 0b10001, 0b10001, 0b10001, 0b10001, 0b01110),
            'V' to intArrayOf(
                0b10001, 0b10001, 0b10001, 0b10001, 0b10001, 0b01010, 0b00100),
            'W' to intArrayOf(
                0b10001, 0b10001, 0b10001, 0b10101, 0b10101, 0b11011, 0b10001),
            'X' to intArrayOf(
                0b10001, 0b10001, 0b01010, 0b00100, 0b01010, 0b10001, 0b10001),
            'Y' to intArrayOf(
                0b10001, 0b10001, 0b01010, 0b00100, 0b00100, 0b00100, 0b00100),
            'Z' to intArrayOf(
                0b11111, 0b00001, 0b00010, 0b00100, 0b01000, 0b10000, 0b11111),
            ' ' to IntArray(ROWS) { 0 }
        )
    }

    private val paint = Paint(Paint.ANTI_ALIAS_FLAG).apply {
        color = ContextCompat.getColor(context, R.color.text_primary)
    }

    /** The wordmark text; upper-cased and rendered as dots. */
    var text: String = "AIRBRIDGE"
        set(value) {
            field = value.uppercase()
            contentDescription = field
            requestLayout()
            invalidate()
        }

    init {
        contentDescription = text
    }

    /** Columns of dots for the current text (5 per glyph + 1 gap between glyphs). */
    private fun columns(): Int {
        if (text.isEmpty()) return 0
        return text.length * 6 - 1
    }

    private fun stepFor(width: Int, height: Int): Float {
        val cols = columns().coerceAtLeast(1)
        val byHeight = height.toFloat() / (ROWS * 2 - 1)
        val byWidth = width.toFloat() / (cols * 2 - 1)
        return minOf(byHeight, byWidth)
    }

    override fun onMeasure(widthMeasureSpec: Int, heightMeasureSpec: Int) {
        val wMode = MeasureSpec.getMode(widthMeasureSpec)
        val hMode = MeasureSpec.getMode(heightMeasureSpec)
        val wSize = MeasureSpec.getSize(widthMeasureSpec)
        val hSize = MeasureSpec.getSize(heightMeasureSpec)

        // Prefer the given height; derive width from it. If width is exact, derive height.
        val height = if (hMode != MeasureSpec.UNSPECIFIED) hSize else dp(26f).toInt()
        val step = stepFor(if (wMode != MeasureSpec.UNSPECIFIED) wSize else Int.MAX_VALUE, height)
        val width = (columns() * 2 - 1) * step
        setMeasuredDimension(
            if (wMode == MeasureSpec.EXACTLY) wSize else width.toInt() + paddingLeft + paddingRight,
            if (hMode == MeasureSpec.EXACTLY) hSize else (ROWS * 2 - 1) * step.toInt() + paddingTop + paddingBottom
        )
    }

    override fun onDraw(canvas: Canvas) {
        val step = stepFor(width - paddingLeft - paddingRight, height - paddingTop - paddingBottom)
        if (step <= 0f) return
        val radius = step * 0.5f
        var col = 0
        for (ch in text) {
            val glyph = GLYPHS[ch] ?: GLYPHS[' ']!!
            for (row in 0 until ROWS) {
                val bits = glyph[row]
                for (c in 0 until 5) {
                    if (bits and (1 shl (4 - c)) != 0) {
                        val cx = paddingLeft + (col + c) * step * 2 + radius
                        val cy = paddingTop + row * step * 2 + radius
                        canvas.drawCircle(cx, cy, radius, paint)
                    }
                }
            }
            col += 6
        }
    }

    private fun dp(value: Float): Float = value * resources.displayMetrics.density
}
