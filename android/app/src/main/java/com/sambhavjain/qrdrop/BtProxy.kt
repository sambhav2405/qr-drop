package com.sambhavjain.qrdrop

import android.Manifest
import android.bluetooth.BluetoothDevice
import android.bluetooth.BluetoothManager
import android.bluetooth.BluetoothSocket
import android.content.Context
import android.content.pm.PackageManager
import android.os.Build
import java.io.InputStream
import java.io.OutputStream
import java.net.InetAddress
import java.net.ServerSocket
import java.net.Socket
import java.util.UUID

/**
 * Bluetooth as one more road to the laptop.
 *
 * The laptop app listens on a Bluetooth serial service (RFCOMM). Here we open a tiny local doorway at 127.0.0.2:<laptop port>;
 * every connection to it is carried over Bluetooth to the laptop. The normal encrypted (pinned certificate) conversation runs
 * unchanged on top, so "127.0.0.2" is just another address in the list and the fastest one that answers wins.
 * The laptop must be paired with this phone once in the system Bluetooth settings.
 */
object BtProxy {
    val SERVICE: UUID = UUID.fromString("5e2b9a3c-7d41-4c58-9a0b-3f6d2e8c1a77")
    const val HOST = "127.0.0.2"

    @Volatile var active = false
        private set
    private var server: ServerSocket? = null
    private var boundPort = -1
    private var boundMac = ""

    fun hasPermission(c: Context) =
        Build.VERSION.SDK_INT < 31 || c.checkSelfPermission(Manifest.permission.BLUETOOTH_CONNECT) == PackageManager.PERMISSION_GRANTED

    @Synchronized
    fun ensure(c: Context, laptopName: String, port: Int) {
        try {
            if (!hasPermission(c)) { active = false; return }
            val adapter = c.getSystemService(BluetoothManager::class.java)?.adapter
            if (adapter == null || !adapter.isEnabled) { active = false; return }
            @Suppress("MissingPermission")
            val dev = adapter.bondedDevices.firstOrNull { it.name.equals(laptopName, ignoreCase = true) }
            if (dev == null) { active = false; return }
            if (server != null && boundPort == port && boundMac == dev.address) { active = true; return }
            runCatching { server?.close() }
            val s = ServerSocket(port, 16, InetAddress.getByName(HOST))
            server = s; boundPort = port; boundMac = dev.address; active = true
            Thread({ acceptLoop(s, dev, adapter) }, "bt-door").apply { isDaemon = true }.start()
        } catch (e: Exception) {
            active = false
        }
    }

    @Suppress("MissingPermission")
    private fun acceptLoop(s: ServerSocket, dev: BluetoothDevice, adapter: android.bluetooth.BluetoothAdapter) {
        while (!s.isClosed) {
            val local = try { s.accept() } catch (e: Exception) { return }
            Thread({
                var bt: BluetoothSocket? = null
                try {
                    adapter.cancelDiscovery()
                    bt = dev.createRfcommSocketToServiceRecord(SERVICE)
                    bt.connect()
                    pipe(local, bt)
                } catch (e: Exception) {
                    runCatching { local.close() }
                    runCatching { bt?.close() }
                }
            }, "bt-link").apply { isDaemon = true }.start()
        }
    }

    private fun pipe(a: Socket, b: BluetoothSocket) {
        val up = Thread { copy(a.getInputStream(), b.outputStream) { runCatching { b.close() }; runCatching { a.close() } } }
        up.isDaemon = true; up.start()
        copy(b.inputStream, a.getOutputStream()) { runCatching { b.close() }; runCatching { a.close() } }
    }

    private fun copy(from: InputStream, to: OutputStream, done: () -> Unit) {
        val buf = ByteArray(16 * 1024)
        try {
            while (true) {
                val n = from.read(buf)
                if (n < 0) break
                to.write(buf, 0, n); to.flush()
            }
        } catch (_: Exception) { } finally { done() }
    }
}
