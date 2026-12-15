package com.airbridge.android.ui

import android.content.Context
import android.util.AttributeSet
import android.view.HapticFeedbackConstants
import com.google.android.material.materialswitch.MaterialSwitch

/**
 * Material switch with a crisp clock-tick haptic on every state change.
 * Purely a UI refinement: checked state and all listeners behave as before.
 */
class AirBridgeSwitch @JvmOverloads constructor(
    context: Context,
    attrs: AttributeSet? = null,
    defStyleAttr: Int = com.google.android.material.R.attr.materialSwitchStyle
) : MaterialSwitch(context, attrs, defStyleAttr) {

    override fun toggle() {
        performHapticFeedback(HapticFeedbackConstants.CLOCK_TICK)
        super.toggle()
    }

    override fun onMeasure(widthMeasureSpec: Int, heightMeasureSpec: Int) {
        // SwitchCompat cannot lay out a null label; an empty one keeps the
        // thumb/track measurement working for switches without text.
        if (text == null) text = ""
        super.onMeasure(widthMeasureSpec, heightMeasureSpec)
    }
}
