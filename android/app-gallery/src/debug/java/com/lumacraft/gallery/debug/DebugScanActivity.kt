package com.lumacraft.gallery.debug

import android.app.Activity
import android.content.ContentUris
import android.graphics.Color
import android.os.Build
import android.os.Bundle
import android.provider.MediaStore
import android.util.Log
import android.view.WindowManager
import android.widget.TextView
import com.lumacraft.shared.organize.AutoOrganizer
import com.lumacraft.shared.organize.FacePerson
import com.lumacraft.shared.organize.OrganizeResult
import com.lumacraft.shared.organize.OrganizerProgress
import com.lumacraft.shared.organize.OrganizerScanMode
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.cancel
import kotlinx.coroutines.launch
import org.json.JSONArray
import org.json.JSONObject
import java.io.File

/**
 * debug-only 验收入口（release 不包含）：
 *
 * `adb shell am start -n com.lumacraft.gallery/.debug.DebugScanActivity \
 *   --es action scan --es mode DEEP`
 *
 * 支持 scan / move / move_new / remove / dump。结果写入
 * `files/debug_scan_summary.json` 并输出到 logcat（tag=DebugScan）。
 * 用于无 UI 自动化/锁屏环境下验证持久人物、手动归属与增量扫描。
 */
class DebugScanActivity : Activity() {

    private val scope = CoroutineScope(SupervisorJob() + Dispatchers.IO)

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        // 锁屏状态下也能显示并保持前台，避免 HyperOS 冻结后台进程导致扫描暂停。
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O_MR1) {
            setShowWhenLocked(true)
            setTurnScreenOn(true)
        } else {
            @Suppress("DEPRECATION")
            window.addFlags(
                WindowManager.LayoutParams.FLAG_SHOW_WHEN_LOCKED or
                    WindowManager.LayoutParams.FLAG_TURN_SCREEN_ON
            )
        }
        window.addFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON)
        setContentView(
            TextView(this).apply {
                text = "LumaCraft 验收扫描运行中…"
                setTextColor(Color.WHITE)
                setBackgroundColor(Color.BLACK)
            }
        )
        val action = intent.getStringExtra(EXTRA_ACTION) ?: ACTION_DUMP
        val modeName = intent.getStringExtra(EXTRA_MODE) ?: OrganizerScanMode.DEEP.name
        val fromPersonId = intent.getLongExtra(EXTRA_FROM, 0L)
        val toPersonId = intent.getLongExtra(EXTRA_TO, 0L)
        val limit = intent.getIntExtra(EXTRA_LIMIT, 1).coerceIn(1, 200)
        Log.i(TAG, "begin action=$action mode=$modeName from=$fromPersonId to=$toPersonId limit=$limit")
        scope.launch {
            val organizer = AutoOrganizer(applicationContext)
            var note = ""
            var result: OrganizeResult? = null
            try {
                when (action) {
                    ACTION_SCAN -> {
                        val mode = try {
                            OrganizerScanMode.valueOf(modeName)
                        } catch (e: Exception) {
                            OrganizerScanMode.DEEP
                        }
                        Log.i(TAG, "scan start mode=$mode")
                        result = organizer.organize(forceRefresh = true, mode = mode) { progress ->
                            if (progress.phase == OrganizerProgress.Phase.DONE ||
                                progress.phase == OrganizerProgress.Phase.CACHED
                            ) {
                                Log.i(
                                    TAG,
                                    "progress ${progress.phase} ${progress.message} " +
                                        "${progress.processed}/${progress.total}"
                                )
                            } else if (progress.processed > 0 &&
                                progress.processed % 1000 == 0
                            ) {
                                Log.i(
                                    TAG,
                                    "progress ${progress.phase} ${progress.processed}/${progress.total}"
                                )
                            }
                        }
                        note = "scan done mode=${result.scanMode} total=${result.totalScanned}"
                        Log.i(TAG, note)
                    }

                    ACTION_MOVE -> {
                        val people = organizer.loadPeople()
                        val source = people.firstOrNull { it.id == fromPersonId }
                        val target = people.firstOrNull { it.id == toPersonId }
                        if (source == null || target == null) {
                            note = "move failed: person missing from=$fromPersonId to=$toPersonId"
                        } else {
                            val ids = source.mediaIds.take(limit)
                            val ok = organizer.movePersonMedia(ids, fromPersonId, toPersonId)
                            organizer.refreshCachedPersonAlbums()
                            note = "move ok=$ok from=$fromPersonId to=$toPersonId ids=${ids.joinToString(",")}"
                        }
                        Log.i(TAG, note)
                    }

                    ACTION_MOVE_NEW -> {
                        val people = organizer.loadPeople()
                        val source = people.firstOrNull { it.id == fromPersonId }
                        if (source == null) {
                            note = "move_new failed: person missing from=$fromPersonId"
                        } else {
                            val ids = source.mediaIds.take(limit)
                            val newId = organizer.movePersonMediaToNewPerson(ids, fromPersonId)
                            organizer.refreshCachedPersonAlbums()
                            note = "move_new newId=$newId from=$fromPersonId ids=${ids.joinToString(",")}"
                        }
                        Log.i(TAG, note)
                    }

                    ACTION_REMOVE -> {
                        val people = organizer.loadPeople()
                        val source = people.firstOrNull { it.id == fromPersonId }
                        if (source == null) {
                            note = "remove failed: person missing from=$fromPersonId"
                        } else {
                            val ids = source.mediaIds.take(limit)
                            val ok = organizer.removePersonMedia(ids, fromPersonId)
                            organizer.refreshCachedPersonAlbums()
                            note = "remove ok=$ok from=$fromPersonId ids=${ids.joinToString(",")}"
                        }
                        Log.i(TAG, note)
                    }

                    else -> {
                        note = "dump only"
                    }
                }
                writeSummary(organizer, action, note, result)
            } catch (t: Throwable) {
                note = "failed: ${t.message}"
                Log.e(TAG, "action failed", t)
                try {
                    writeSummary(organizer, action, note, result)
                } catch (e: Throwable) {
                    Log.e(TAG, "write summary failed", e)
                }
            } finally {
                Log.i(TAG, "finish action=$action note=$note")
                runOnUiThread { finish() }
            }
        }
    }

    override fun onDestroy() {
        scope.cancel()
        super.onDestroy()
    }

    private suspend fun writeSummary(
        organizer: AutoOrganizer,
        action: String,
        note: String,
        result: OrganizeResult?
    ) {
        val people = organizer.loadPeople()
        val cache = organizer.loadCached()
        val json = JSONObject().apply {
            put("action", action)
            put("note", note)
            put("generatedAtMs", System.currentTimeMillis())
            result?.let {
                put("scanMode", it.scanMode)
                put("scannedAt", it.scannedAt)
                put("totalScanned", it.totalScanned)
            }
            put("peopleCount", people.size)
            put("expandedSections", readExpandedSections())
            put("people", JSONArray().apply {
                for (person in people) put(personJson(person))
            })
            put("albums", JSONArray().apply {
                cache?.smartAlbums?.forEach { album ->
                    put(JSONObject().apply {
                        put("id", album.id)
                        put("title", album.title)
                        put("kind", album.kind.name)
                        put("count", album.mediaIds.size)
                    })
                }
            })
        }
        val file = File(filesDir, SUMMARY_FILE)
        file.writeText(json.toString(2), Charsets.UTF_8)
        Log.i(
            TAG,
            "summary people=${people.size} expanded=${json.opt("expandedSections")} " +
                "scanMode=${json.optString("scanMode")} file=${file.absolutePath}"
        )
        val suspicious = json.optInt("suspiciousMediaCount", 0)
        Log.i(TAG, "summary suspiciousMediaCount=$suspicious")
    }

    private fun personJson(person: FacePerson): JSONObject {
        val suspicious = ArrayList<String>()
        val samples = JSONArray()
        val ids = person.mediaIds.take(MAX_SAMPLES)
        for (id in ids) {
            val info = queryMediaInfo(id)
            if (info != null) {
                samples.put(info)
                val name = info.optString("name").lowercase()
                val path = info.optString("path").lowercase()
                val combined = "$name $path"
                if (SUSPICIOUS_TOKENS.any { combined.contains(it) }) {
                    suspicious.add("$id:${info.optString("name")}:${info.optString("path")}")
                }
            }
        }
        return JSONObject().apply {
            put("id", person.id)
            put("name", person.name)
            put("mediaCount", person.mediaIds.size)
            put("manualCount", person.manualMediaIds.size)
            put("excludedCount", person.excludedMediaIds.size)
            put("externalCount", person.externalMediaUris.size)
            put("mediaIdsSample", JSONArray().apply {
                person.mediaIds.take(MAX_ID_SAMPLE).forEach { put(it) }
            })
            put("manualIdsSample", JSONArray().apply {
                person.manualMediaIds.take(MAX_ID_SAMPLE).forEach { put(it) }
            })
            put("excludedIdsSample", JSONArray().apply {
                person.excludedMediaIds.take(MAX_ID_SAMPLE).forEach { put(it) }
            })
            put("mediaSamples", samples)
            put("suspiciousSamples", JSONArray().apply { suspicious.forEach { put(it) } })
        }
    }

    private fun queryMediaInfo(id: Long): JSONObject? {
        val uri = ContentUris.withAppendedId(
            MediaStore.Images.Media.EXTERNAL_CONTENT_URI,
            id
        )
        return try {
            contentResolver.query(
                uri,
                arrayOf(MediaStore.MediaColumns.DISPLAY_NAME, MediaStore.MediaColumns.RELATIVE_PATH),
                null,
                null,
                null
            )?.use { cursor ->
                if (!cursor.moveToFirst()) return null
                JSONObject().apply {
                    put("id", id)
                    put("name", cursor.getString(0) ?: "")
                    put("path", cursor.getString(1) ?: "")
                }
            }
        } catch (e: Exception) {
            null
        }
    }

    private fun readExpandedSections(): String {
        val prefs = getSharedPreferences("organizer_ui", MODE_PRIVATE)
        return prefs.getStringSet("expanded_sections", emptySet())?.sorted()?.joinToString(",") ?: ""
    }

    companion object {
        private const val TAG = "DebugScan"
        private const val SUMMARY_FILE = "debug_scan_summary.json"
        private const val MAX_SAMPLES = 40
        private const val MAX_ID_SAMPLE = 200
        private const val EXTRA_ACTION = "action"
        private const val EXTRA_MODE = "mode"
        private const val EXTRA_FROM = "from"
        private const val EXTRA_TO = "to"
        private const val EXTRA_LIMIT = "limit"
        private const val ACTION_SCAN = "scan"
        private const val ACTION_MOVE = "move"
        private const val ACTION_MOVE_NEW = "move_new"
        private const val ACTION_REMOVE = "remove"
        private const val ACTION_DUMP = "dump"
        private val SUSPICIOUS_TOKENS = listOf(
            "screenshot", "screen_shot", "screen-shot", "chat", "wechat", "weixin",
            "mmexport", "emoji", "sticker", "cartoon", "meme", "聊天", "零食", "表情", "贴纸"
        )
    }
}
