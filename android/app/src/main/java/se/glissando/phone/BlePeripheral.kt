package se.glissando.phone

import android.annotation.SuppressLint
import android.bluetooth.BluetoothDevice
import android.bluetooth.BluetoothGatt
import android.bluetooth.BluetoothGattCharacteristic
import android.bluetooth.BluetoothGattDescriptor
import android.bluetooth.BluetoothGattServer
import android.bluetooth.BluetoothGattServerCallback
import android.bluetooth.BluetoothGattService
import android.bluetooth.BluetoothManager
import android.bluetooth.BluetoothProfile
import android.bluetooth.le.AdvertiseCallback
import android.bluetooth.le.AdvertiseData
import android.bluetooth.le.AdvertiseSettings
import android.content.Context
import android.os.Build
import android.os.Handler
import android.os.ParcelUuid
import android.util.Log
import java.util.ArrayDeque
import java.util.UUID

/**
 * The phone's side of the link: it advertises its own Glissando service (not the PCs' one, so the two PCs never
 * mistake it for each other) and the PC connects as central, writes frames to RX and subscribes to TX. Every
 * callback is handed to [main], so the rest of the app runs on one thread.
 */
@SuppressLint("MissingPermission")
class BlePeripheral(
    private val ctx: Context,
    private val main: Handler,
    private val onPacket: (ByteArray) -> Unit,
    private val onLink: (Boolean) -> Unit,
    private val onStatus: (String) -> Unit,
) {
    companion object {
        val SERVICE: UUID = UUID.fromString("6c1d0a20-9a3e-4b8f-8d2e-7f5c1e2a3b40")
        val RX: UUID = UUID.fromString("6c1d0a21-9a3e-4b8f-8d2e-7f5c1e2a3b40")
        val TX: UUID = UUID.fromString("6c1d0a22-9a3e-4b8f-8d2e-7f5c1e2a3b40")
        val CCCD: UUID = UUID.fromString("00002902-0000-1000-8000-00805f9b34fb")
        private const val TAG = "GlissandoBle"
    }

    private val manager = ctx.getSystemService(Context.BLUETOOTH_SERVICE) as BluetoothManager
    private var server: BluetoothGattServer? = null
    private var tx: BluetoothGattCharacteristic? = null
    private var device: BluetoothDevice? = null
    private var subscribed = false
    private var advertising = false
    private var sending = false
    private val queue = ArrayDeque<ByteArray>()
    private var stopped = false

    val linked get() = subscribed && device != null

    fun start() {
        val adapter = manager.adapter
        if (adapter == null || !adapter.isEnabled) { onStatus("Bluetooth är avstängt"); return }
        val s = manager.openGattServer(ctx, callback) ?: run { onStatus("kunde inte starta Bluetooth-servern"); return }
        server = s
        val service = BluetoothGattService(SERVICE, BluetoothGattService.SERVICE_TYPE_PRIMARY)
        val rx = BluetoothGattCharacteristic(RX,
            BluetoothGattCharacteristic.PROPERTY_WRITE or BluetoothGattCharacteristic.PROPERTY_WRITE_NO_RESPONSE,
            BluetoothGattCharacteristic.PERMISSION_WRITE)
        val t = BluetoothGattCharacteristic(TX, BluetoothGattCharacteristic.PROPERTY_NOTIFY, BluetoothGattCharacteristic.PERMISSION_READ)
        t.addDescriptor(BluetoothGattDescriptor(CCCD, BluetoothGattDescriptor.PERMISSION_READ or BluetoothGattDescriptor.PERMISSION_WRITE))
        service.addCharacteristic(rx)
        service.addCharacteristic(t)
        tx = t
        s.addService(service)   // advertising starts in onServiceAdded
    }

    fun stop() {
        stopped = true
        stopAdvertising()
        try { device?.let { server?.cancelConnection(it) } } catch (_: Exception) {}
        try { server?.close() } catch (_: Exception) {}
        server = null; device = null; subscribed = false
    }

    fun send(packet: ByteArray) {
        if (!linked) return
        if (queue.size > 64) queue.clear()   // the PC is not reading: do not build up seconds of lag
        queue.add(packet)
        pump()
    }

    private fun pump() {
        if (sending) return
        val d = device ?: return
        val s = server ?: return
        val c = tx ?: return
        val p = queue.poll() ?: return
        sending = true
        val ok = if (Build.VERSION.SDK_INT >= 33) {
            s.notifyCharacteristicChanged(d, c, false, p) == BluetoothGatt.GATT_SUCCESS
        } else {
            @Suppress("DEPRECATION")
            c.value = p
            @Suppress("DEPRECATION")
            s.notifyCharacteristicChanged(d, c, false)
        }
        if (!ok) { sending = false; queue.clear() }
    }

    private fun startAdvertising() {
        if (advertising || stopped) return
        val adv = manager.adapter?.bluetoothLeAdvertiser ?: run { onStatus("mobilen kan inte annonsera över Bluetooth LE"); return }
        val settings = AdvertiseSettings.Builder()
            .setAdvertiseMode(AdvertiseSettings.ADVERTISE_MODE_LOW_LATENCY)
            .setTxPowerLevel(AdvertiseSettings.ADVERTISE_TX_POWER_MEDIUM)
            .setConnectable(true)
            .setTimeout(0)
            .build()
        val data = AdvertiseData.Builder().addServiceUuid(ParcelUuid(SERVICE)).setIncludeDeviceName(false).build()
        adv.startAdvertising(settings, data, advCallback)
        advertising = true
    }

    private fun stopAdvertising() {
        if (!advertising) return
        advertising = false
        try { manager.adapter?.bluetoothLeAdvertiser?.stopAdvertising(advCallback) } catch (_: Exception) {}
    }

    private val advCallback = object : AdvertiseCallback() {
        override fun onStartSuccess(settingsInEffect: AdvertiseSettings?) {
            main.post { if (!linked) onStatus("väntar på datorn") }
        }
        override fun onStartFailure(errorCode: Int) {
            main.post { advertising = false; onStatus("kunde inte annonsera (fel $errorCode)") }
        }
    }

    private val callback = object : BluetoothGattServerCallback() {
        override fun onServiceAdded(status: Int, service: BluetoothGattService?) {
            main.post { if (status == BluetoothGatt.GATT_SUCCESS) startAdvertising() else onStatus("tjänsten kunde inte läggas till ($status)") }
        }

        override fun onConnectionStateChange(d: BluetoothDevice, status: Int, newState: Int) {
            main.post {
                Log.i(TAG, "connection ${d.address} state=$newState status=$status")
                if (newState == BluetoothProfile.STATE_CONNECTED) {
                    if (device != null && device != d) { try { server?.cancelConnection(d) } catch (_: Exception) {}; return@post }
                    device = d
                    stopAdvertising()
                    onStatus("ansluten, väntar på inloggning")
                } else if (newState == BluetoothProfile.STATE_DISCONNECTED && d == device) {
                    val was = linked
                    device = null; subscribed = false; sending = false; queue.clear()
                    if (was) onLink(false)
                    startAdvertising()
                }
            }
        }

        override fun onCharacteristicWriteRequest(d: BluetoothDevice, requestId: Int, characteristic: BluetoothGattCharacteristic,
                                                  preparedWrite: Boolean, responseNeeded: Boolean, offset: Int, value: ByteArray?) {
            if (responseNeeded) server?.sendResponse(d, requestId, BluetoothGatt.GATT_SUCCESS, 0, null)
            if (characteristic.uuid == RX && value != null) { val v = value.copyOf(); main.post { if (d == device) onPacket(v) } }
        }

        override fun onDescriptorWriteRequest(d: BluetoothDevice, requestId: Int, descriptor: BluetoothGattDescriptor,
                                              preparedWrite: Boolean, responseNeeded: Boolean, offset: Int, value: ByteArray?) {
            if (responseNeeded) server?.sendResponse(d, requestId, BluetoothGatt.GATT_SUCCESS, 0, null)
            if (descriptor.uuid != CCCD) return
            val on = value != null && value.isNotEmpty() && (value[0].toInt() and 1) != 0
            main.post {
                if (d != device) device = d
                if (on == subscribed) return@post
                subscribed = on
                onLink(on)
            }
        }

        override fun onDescriptorReadRequest(d: BluetoothDevice, requestId: Int, offset: Int, descriptor: BluetoothGattDescriptor) {
            val v = if (subscribed) BluetoothGattDescriptor.ENABLE_NOTIFICATION_VALUE else BluetoothGattDescriptor.DISABLE_NOTIFICATION_VALUE
            server?.sendResponse(d, requestId, BluetoothGatt.GATT_SUCCESS, 0, v)
        }

        override fun onNotificationSent(d: BluetoothDevice, status: Int) {
            main.post { sending = false; pump() }
        }

        override fun onMtuChanged(d: BluetoothDevice, mtu: Int) {
            Log.i(TAG, "mtu $mtu")
        }
    }
}
