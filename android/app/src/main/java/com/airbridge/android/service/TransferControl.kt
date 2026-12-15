package com.airbridge.android.service

/**
 * Bridges the "Stop" action in the notification (and the in-app Cancel button)
 * to whatever transfer is actually running.
 */
object TransferControl {
    @Volatile
    private var handler: (() -> Unit)? = null

    fun setHandler(handler: (() -> Unit)?) {
        this.handler = handler
    }

    fun cancelActive() {
        handler?.invoke()
    }
}
