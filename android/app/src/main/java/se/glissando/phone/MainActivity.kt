package se.glissando.phone

import android.Manifest
import android.app.Activity
import android.content.Intent
import android.graphics.Typeface
import android.net.Uri
import android.os.Build
import android.os.Bundle
import android.provider.Settings
import android.text.InputType
import android.view.View
import android.widget.Button
import android.widget.EditText
import android.widget.LinearLayout
import android.widget.ScrollView
import android.widget.SeekBar
import android.widget.TextView

/** Settings: the passphrase, pointer speed, and the two switches Android wants flipped by hand. */
class MainActivity : Activity() {
    private lateinit var status: TextView
    private lateinit var steps: TextView
    private lateinit var restartInfo: TextView

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        val pad = (16 * resources.displayMetrics.density).toInt()
        val col = LinearLayout(this).apply { orientation = LinearLayout.VERTICAL; setPadding(pad, pad, pad, pad) }

        fun label(t: String, bold: Boolean = false) = TextView(this).apply {
            text = t; textSize = if (bold) 18f else 15f
            if (bold) setTypeface(typeface, Typeface.BOLD)
            setPadding(0, pad / 2, 0, pad / 4)
        }.also { col.addView(it) }

        val version = try { packageManager.getPackageInfo(packageName, 0).versionName } catch (e: Exception) { "?" }
        label("Glissando $version", true)
        label("Status", true)
        status = label(Status.text)
        steps = label("")

        label("Skärmen på datorn", true)
        label("Visa mobilens skärm, eller en enda app, i ett fönster på datorn och styr den därifrån. Android frågar varje gång " +
            "vad som får delas. Datorn och mobilen måste nå varandra över Wi-Fi Direct eller ett hemnät.")
        col.addView(Button(this).apply {
            text = "Visa skärmen på datorn"
            setOnClickListener {
                if (MirrorService.instance != null) { android.widget.Toast.makeText(this@MainActivity, "Skärmen delas redan.", android.widget.Toast.LENGTH_SHORT).show(); return@setOnClickListener }
                startActivity(Intent(this@MainActivity, MirrorActivity::class.java))
            }
        })
        col.addView(Button(this).apply {
            text = "Sluta visa skärmen"
            setOnClickListener { MirrorService.stop(this@MainActivity) }
        })

        label("Lösenfras", true)
        label("Samma lösenfras som Glissando på datorn (Inställningar på datorn).")
        val pass = EditText(this).apply {
            setText(Prefs.passphrase(this@MainActivity))
            inputType = InputType.TYPE_CLASS_TEXT or InputType.TYPE_TEXT_VARIATION_VISIBLE_PASSWORD
            setSingleLine()
        }
        col.addView(pass)
        col.addView(Button(this).apply {
            text = "Spara lösenfras"
            setOnClickListener {
                Prefs.setPassphrase(this@MainActivity, Passphrases.normalize(pass.text.toString()))
                pass.setText(Prefs.passphrase(this@MainActivity))
                GlissandoService.instance?.restartLink()
                refresh()
            }
        })

        label("Pekarens fart", true)
        val speedText = label("")
        val bar = SeekBar(this).apply {
            max = 45
            progress = (Prefs.speed(this@MainActivity) * 10).toInt() - 5
            setOnSeekBarChangeListener(object : SeekBar.OnSeekBarChangeListener {
                override fun onProgressChanged(s: SeekBar?, p: Int, fromUser: Boolean) {
                    val v = (p + 5) / 10f
                    speedText.text = "%.1f mobilpixlar per musrörelse".format(v)
                    if (fromUser) Prefs.setSpeed(this@MainActivity, v)
                }
                override fun onStartTrackingTouch(s: SeekBar?) {}
                override fun onStopTrackingTouch(s: SeekBar?) {}
            })
        }
        speedText.text = "%.1f mobilpixlar per musrörelse".format(Prefs.speed(this))
        col.addView(bar)

        label("Inställningar i Android", true)
        col.addView(Button(this).apply {
            text = "1. Ge Bluetooth-behörighet"
            setOnClickListener {
                if (Build.VERSION.SDK_INT >= 31)
                    requestPermissions(arrayOf(Manifest.permission.BLUETOOTH_ADVERTISE, Manifest.permission.BLUETOOTH_CONNECT), 1)
            }
        })
        col.addView(Button(this).apply {
            text = "2. Tillåt begränsade inställningar (Appinfo → ⋮)"
            setOnClickListener {
                startActivity(Intent(Settings.ACTION_APPLICATION_DETAILS_SETTINGS, Uri.parse("package:$packageName")))
            }
        })
        col.addView(Button(this).apply {
            text = "3. Slå på Glissando under Tillgänglighet"
            setOnClickListener { startActivity(Intent(Settings.ACTION_ACCESSIBILITY_SETTINGS)) }
        })
        label("Steg 2 behövs bara om Android gråar ut Glissando i steg 3: appar som inte kommer från Play Butik måste först få \"Tillåt begränsade inställningar\" i Appinfo, menyn med tre prickar uppe till höger.")

        label("Snabbinställningar", true)
        col.addView(Button(this).apply {
            text = "Lägg till Glissando i snabbinställningarna"
            setOnClickListener { addTile() }
        })
        label("Rutan slår av och på Glissando från menyn du drar ner från skärmens överkant. Går knappen inte (Android före 13): " +
            "dra ner menyn helt, tryck på pennan (Redigera) och dra rutan Glissando från de tillgängliga knapparna.")

        label("BankID", true)
        col.addView(android.widget.CheckBox(this).apply {
            text = "Stäng av Glissando när BankID öppnas"
            isChecked = Prefs.pauseForBankId(this@MainActivity)
            setOnCheckedChangeListener { _, on -> Prefs.setPauseForBankId(this@MainActivity, on) }
        })
        label("BankID vägrar fungera när en app får styra skärmen. Glissando stänger därför av sig själv när BankID kommer fram " +
            "och slås på igen en minut senare (är BankID kvar då, väntar den en minut till).")
        restartInfo = label("")
        col.addView(Button(this).apply {
            text = "Tillåt notis när Glissando ska slås på igen"
            setOnClickListener { if (Build.VERSION.SDK_INT >= 33) requestPermissions(arrayOf(Manifest.permission.POST_NOTIFICATIONS), 2) }
        })

        label("Så används den", true)
        label("Mobilen ligger vid en kant av en skärm på datorn; välj vilken i Glissando på datorn (Inställningar → Mobil). " +
            "Skjut muspekaren mot den kanten så dyker pekaren upp här. Vänsterklick = tryck, håll = långt tryck, dra = svep. " +
            "Högerklick och Esc = Tillbaka, mittenklick och Windows-tangenten = Hem. Mushjulet scrollar. " +
            "Klicka i ett textfält och skriv på datorns tangentbord. Ctrl+Alt+Esc på datorn tar alltid tillbaka musen.")

        // Android 15 draws apps edge to edge: keep the top (Status) clear of the status bar and camera.
        setContentView(ScrollView(this).apply { fitsSystemWindows = true; addView(col) })
    }

    private fun addTile() {
        if (Build.VERSION.SDK_INT < 33) {
            android.widget.Toast.makeText(this, "Dra ner menyn, tryck på pennan och lägg till Glissando.", android.widget.Toast.LENGTH_LONG).show()
            return
        }
        val sbm = getSystemService(android.app.StatusBarManager::class.java) ?: return
        sbm.requestAddTileService(
            android.content.ComponentName(this, GlissandoTile::class.java), "Glissando",
            android.graphics.drawable.Icon.createWithResource(this, android.R.drawable.ic_menu_mylocation),
            mainExecutor) { result ->
            val msg = when (result) {
                android.app.StatusBarManager.TILE_ADD_REQUEST_RESULT_TILE_ADDED -> "Rutan Glissando är tillagd."
                android.app.StatusBarManager.TILE_ADD_REQUEST_RESULT_TILE_ALREADY_ADDED -> "Rutan finns redan: dra ner menyn helt och bläddra."
                android.app.StatusBarManager.TILE_ADD_REQUEST_RESULT_TILE_NOT_ADDED -> "Rutan lades inte till."
                else -> "Android lade inte till rutan (kod $result). Lägg till den med pennan i menyn."
            }
            android.widget.Toast.makeText(this, msg, android.widget.Toast.LENGTH_LONG).show()
        }
    }

    override fun onResume() {
        super.onResume()
        // Opening Glissando means it is wanted: make sure the service is listed under Tillgänglighet again.
        Restarter.hideService(this, false)
        Status.listener = { t -> runOnUiThread { status.text = t } }
        status.text = Status.text
        refresh()
    }

    override fun onPause() {
        Status.listener = null
        super.onPause()
    }

    override fun onRequestPermissionsResult(requestCode: Int, permissions: Array<out String>, grantResults: IntArray) {
        super.onRequestPermissionsResult(requestCode, permissions, grantResults)
        GlissandoService.instance?.restartLink()
        refresh()
    }

    private fun refresh() {
        val missing = ArrayList<String>()
        if (Build.VERSION.SDK_INT >= 31 && (checkSelfPermission(Manifest.permission.BLUETOOTH_ADVERTISE) != android.content.pm.PackageManager.PERMISSION_GRANTED ||
                checkSelfPermission(Manifest.permission.BLUETOOTH_CONNECT) != android.content.pm.PackageManager.PERMISSION_GRANTED)) missing.add("Bluetooth-behörighet (1)")
        if (GlissandoService.instance == null)
            missing.add(if (Prefs.pausedForBankId(this)) "tillgänglighetstjänsten (3), avstängd för BankID" else "tillgänglighetstjänsten (3)")
        if (Prefs.passphrase(this).isEmpty()) missing.add("lösenfras")
        steps.text = if (missing.isEmpty()) "Allt är på plats." else "Saknas: " + missing.joinToString(", ")
        steps.visibility = View.VISIBLE
        restartInfo.text = if (Restarter.canSwitchOn(this))
            "Automatisk påslagning: tillåten."
        else
            "Automatisk påslagning: inte tillåten än. Android låter bara en app slå på sin egen tillgänglighetstjänst om den " +
            "fått rätten via adb från en dator, en gång:\n  adb shell pm grant $packageName android.permission.WRITE_SECURE_SETTINGS\n" +
            "Utan den får du i stället en notis efter en minut som tar dig till Tillgänglighet. " +
            "Samma rätt låter rutan Glissando i snabbinställningarna (dra ner från skärmens överkant, pennan, lägg till) slå på tjänsten direkt."
    }
}
