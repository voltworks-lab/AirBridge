package com.airbridge.android.ui

import android.animation.Animator
import android.animation.AnimatorListenerAdapter
import android.animation.ObjectAnimator
import android.animation.ValueAnimator
import android.annotation.SuppressLint
import android.view.HapticFeedbackConstants
import android.view.MotionEvent
import android.view.View
import android.view.animation.PathInterpolator
import com.google.android.material.progressindicator.LinearProgressIndicator

/**
 * AirBridge motion system: critically damped, low-overshoot easing only.
 *
 * - Emphasized decelerate curve (0.2, 0, 0, 1) for glides.
 * - Press feedback: 1.0 -> 0.97 in 90ms, clean 160ms release (no elastic wobble).
 * - Active beacon breath and modal sheet transitions, all event driven.
 */
object FluidMotion {

    private val fluidEase = PathInterpolator(0.2f, 0f, 0f, 1f)
    private val pressEase = PathInterpolator(0.3f, 0f, 0.8f, 0.15f)

    /** Subtle 0.97 press-in with a clean, non-overshooting release. */
    @SuppressLint("ClickableViewAccessibility")
    fun applyAquaSpringTouch(vararg views: View) {
        for (v in views) {
            v.setOnTouchListener { target, event ->
                when (event.actionMasked) {
                    MotionEvent.ACTION_DOWN -> {
                        target.animate().cancel()
                        target.animate()
                            .scaleX(0.97f)
                            .scaleY(0.97f)
                            .setDuration(90)
                            .setInterpolator(pressEase)
                            .start()
                    }
                    MotionEvent.ACTION_UP, MotionEvent.ACTION_CANCEL -> {
                        target.animate().cancel()
                        target.animate()
                            .scaleX(1.0f)
                            .scaleY(1.0f)
                            .setDuration(160)
                            .setInterpolator(fluidEase)
                            .start()
                    }
                }
                false
            }
        }
    }

    fun animateStaggeredEntrance(vararg views: View) {
        val density = views.firstOrNull()?.resources?.displayMetrics?.density ?: 3f
        val offsetPx = 14f * density
        views.forEachIndexed { index, view ->
            view.alpha = 0f
            view.translationY = offsetPx
            view.animate()
                .alpha(1f)
                .translationY(0f)
                .setStartDelay(index * 45L)
                .setDuration(300)
                .setInterpolator(fluidEase)
                .start()
        }
    }

    /** Breathing beacon, used only while a transfer is actually running. */
    fun startAquaPulse(dotView: View): ValueAnimator {
        return ValueAnimator.ofFloat(1f, 0.45f).apply {
            duration = 900
            repeatCount = ValueAnimator.INFINITE
            repeatMode = ValueAnimator.REVERSE
            interpolator = fluidEase
            addUpdateListener { anim ->
                val v = anim.animatedValue as Float
                dotView.alpha = v
            }
            start()
        }
    }

    /** Glides a pill between two dock positions in ~220ms with no overshoot. */
    fun glidePill(pill: View, fromX: Float, toX: Float) {
        ValueAnimator.ofFloat(fromX, toX).apply {
            duration = 220
            interpolator = fluidEase
            addUpdateListener { anim ->
                pill.translationX = anim.animatedValue as Float
            }
            start()
        }
    }

    fun animateProgressSmooth(indicator: LinearProgressIndicator, targetPercent: Int) {
        val clamped = targetPercent.coerceIn(0, 100)
        if (android.os.Build.VERSION.SDK_INT >= android.os.Build.VERSION_CODES.N) {
            indicator.setProgress(clamped, true)
        } else {
            ObjectAnimator.ofInt(indicator, "progress", indicator.progress, clamped).apply {
                duration = 220
                interpolator = fluidEase
                start()
            }
        }
    }

    fun openFluidSheet(overlayRoot: View, scrim: View, sheet: View) {
        overlayRoot.visibility = View.VISIBLE
        scrim.alpha = 0f
        sheet.post {
            sheet.translationY = sheet.height.toFloat().coerceAtLeast(800f)
            sheet.alpha = 0.9f
            scrim.animate()
                .alpha(1f)
                .setDuration(200)
                .setInterpolator(fluidEase)
                .start()
            sheet.animate()
                .translationY(0f)
                .alpha(1f)
                .setDuration(260)
                .setInterpolator(fluidEase)
                .start()
        }
    }

    fun closeFluidSheet(overlayRoot: View, scrim: View, sheet: View) {
        scrim.animate()
            .alpha(0f)
            .setDuration(180)
            .setInterpolator(fluidEase)
            .start()
        sheet.animate()
            .translationY(sheet.height.toFloat().coerceAtLeast(800f))
            .alpha(0.6f)
            .setDuration(220)
            .setInterpolator(fluidEase)
            .setListener(object : AnimatorListenerAdapter() {
                override fun onAnimationEnd(animation: Animator) {
                    sheet.animate().setListener(null)
                    overlayRoot.visibility = View.GONE
                }
            })
            .start()
    }

    /** Crisp tap haptic for pills, docks and toggles. */
    fun tapHaptic(view: View, constant: Int = HapticFeedbackConstants.KEYBOARD_TAP) {
        view.performHapticFeedback(constant)
    }
}
