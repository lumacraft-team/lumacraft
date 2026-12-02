package com.lumacraft.gallery.organize

import android.app.Activity
import android.content.Context
import android.content.Intent
import android.net.Uri
import android.os.Bundle
import android.widget.EditText
import androidx.activity.OnBackPressedCallback
import androidx.activity.result.contract.ActivityResultContract
import androidx.activity.result.contract.ActivityResultContracts
import androidx.appcompat.app.AppCompatActivity
import androidx.core.view.isVisible
import androidx.lifecycle.lifecycleScope
import androidx.recyclerview.widget.GridLayoutManager
import com.google.android.material.dialog.MaterialAlertDialogBuilder
import com.google.android.material.snackbar.Snackbar
import com.lumacraft.gallery.R
import com.lumacraft.gallery.data.GalleryMediaSource
import com.lumacraft.gallery.databinding.ActivityPersonDetailBinding
import com.lumacraft.gallery.util.GridColumns
import com.lumacraft.gallery.util.ViewerLauncher
import com.lumacraft.shared.organize.AutoOrganizer
import com.lumacraft.shared.organize.ExternalMedia
import com.lumacraft.shared.organize.FacePerson
import com.lumacraft.shared.organize.MediaItem
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext

/**
 * 人物详情/人物组：
 * - 网格展示该人物的照片，点按进入现有查看器；
 * - 长按照片进入多选，底部操作栏支持“移动到其他人物 / 新建人物 / 移出人物”；
 * - 工具栏支持重命名，所有修改立即写入 FacePersonStore 并同步整理缓存。
 *
 * 操作通过 [AutoOrganizer] 完成，其内部 FacePersonStore 按文件路径共享实例，
 * 因此与整理页看到的是同一份持久数据。
 */
class PersonDetailActivity : AppCompatActivity() {

    private lateinit var binding: ActivityPersonDetailBinding
    private lateinit var adapter: PersonMediaAdapter
    private val source: GalleryMediaSource by lazy { GalleryMediaSource(this) }
    private val organizer: AutoOrganizer by lazy { AutoOrganizer(applicationContext) }

    private var personId = 0L
    private var person: FacePerson? = null
    private val items = ArrayList<MediaItem>()
    private val selected = LinkedHashSet<Long>()
    private var externalUrisById: Map<Long, String> = emptyMap()
    private var selecting = false
    private var changed = false
    private var loadJob: Job? = null
    private var mutationJob: Job? = null

    /** 系统文件选择器：ACTION_OPEN_DOCUMENT 支持 takePersistableUriPermission。 */
    private val externalPhotoPicker = registerForActivityResult(
        object : ActivityResultContract<Array<String>, List<Uri>>() {
            override fun createIntent(context: Context, input: Array<String>): Intent {
                return Intent(Intent.ACTION_OPEN_DOCUMENT).apply {
                    addCategory(Intent.CATEGORY_OPENABLE)
                    type = input.firstOrNull() ?: "image/*"
                    putExtra(Intent.EXTRA_ALLOW_MULTIPLE, true)
                    addFlags(
                        Intent.FLAG_GRANT_READ_URI_PERMISSION or
                            Intent.FLAG_GRANT_PERSISTABLE_URI_PERMISSION
                    )
                }
            }

            override fun parseResult(resultCode: Int, intent: Intent?): List<Uri> {
                if (resultCode != Activity.RESULT_OK || intent == null) return emptyList()
                val clip = intent.clipData
                if (clip != null) {
                    return (0 until clip.itemCount).mapNotNull { clip.getItemAt(it).uri }
                }
                return listOfNotNull(intent.data)
            }
        }
    ) { uris ->
        addExternalPhotos(uris)
    }

    private val viewerLauncher = registerForActivityResult(
        ActivityResultContracts.StartActivityForResult()
    ) { result ->
        if (result.resultCode == Activity.RESULT_OK) {
            // 查看器中可能删除了照片，刷新网格并让整理页重新读取。
            changed = true
            setResult(RESULT_OK)
            loadPerson()
        }
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        binding = ActivityPersonDetailBinding.inflate(layoutInflater)
        setContentView(binding.root)
        personId = intent.getLongExtra(EXTRA_PERSON_ID, 0L)
        if (personId <= 0L) {
            finish()
            return
        }
        binding.toolbar.setNavigationOnClickListener {
            if (selecting) exitSelection() else finishWithResult()
        }
        binding.toolbar.inflateMenu(R.menu.menu_person_detail)
        binding.toolbar.setOnMenuItemClickListener { item ->
            when (item.itemId) {
                R.id.action_rename_person -> {
                    showRenameDialog()
                    true
                }
                R.id.action_add_external_photos -> {
                    try {
                        externalPhotoPicker.launch(arrayOf("image/*"))
                    } catch (e: Exception) {
                        snackbar(getString(R.string.person_detail_external_failed))
                    }
                    true
                }
                else -> false
            }
        }
        binding.moveButton.setOnClickListener { showMoveDialog() }
        binding.removeButton.setOnClickListener { confirmRemoveSelected() }
        onBackPressedDispatcher.addCallback(this, object : OnBackPressedCallback(true) {
            override fun handleOnBackPressed() {
                if (selecting) {
                    exitSelection()
                } else {
                    finishWithResult()
                }
            }
        })
        setupRecycler()
        loadPerson()
    }

    override fun onDestroy() {
        loadJob?.cancel()
        mutationJob?.cancel()
        super.onDestroy()
    }

    private fun setupRecycler() {
        adapter = PersonMediaAdapter(
            onClick = { item ->
                if (selecting) toggleSelection(item.id) else openViewer(item)
            },
            onLongClick = { item ->
                if (!selecting) {
                    selecting = true
                    selected.clear()
                    selected.add(item.id)
                    render()
                }
            }
        )
        binding.recycler.layoutManager = GridLayoutManager(this, GridColumns.albumDetail(this))
        binding.recycler.adapter = adapter
    }

    private fun loadPerson() {
        loadJob?.cancel()
        loadJob = lifecycleScope.launch {
            binding.loadingProgress.isVisible = true
            try {
                val people = withContext(Dispatchers.IO) { organizer.loadPeople() }
                val current = people.firstOrNull { it.id == personId }
                if (current == null) {
                    if (!changed) {
                        Snackbar.make(
                            binding.root,
                            R.string.person_detail_missing,
                            Snackbar.LENGTH_SHORT
                        ).show()
                    }
                    setResult(RESULT_OK)
                    finish()
                    return@launch
                }
                val map = withContext(Dispatchers.IO) { source.queryByIds(current.mediaIds) }
                val externalUris = current.externalMediaUris
                externalUrisById = externalUris.associateBy { ExternalMedia.stableId(it) }
                val externalItems = ExternalMediaResolver.load(
                    this@PersonDetailActivity,
                    externalUris
                ).filterNot { external ->
                    // 极端情况：外部 URI 其实也属于 MediaStore 且已被自动归类，避免重复显示。
                    map.values.any { it.uri == external.uri }
                }
                val ordered = current.mediaIds.mapNotNull { map[it] } + externalItems
                person = current
                items.clear()
                items.addAll(ordered)
                val availableIds = items.mapTo(HashSet(items.size)) { it.id }
                selected.retainAll(availableIds)
                if (selected.isEmpty()) selecting = false
                binding.toolbar.title = current.name
                render()
            } catch (e: CancellationException) {
                throw e
            } catch (e: Exception) {
                Snackbar.make(
                    binding.root,
                    R.string.person_detail_load_failed,
                    Snackbar.LENGTH_LONG
                ).show()
                render()
            } finally {
                binding.loadingProgress.isVisible = false
            }
        }
    }

    private fun render() {
        adapter.setSelection(selecting, selected.toSet())
        adapter.submitList(items.toList())
        binding.emptyView.isVisible = items.isEmpty()
        binding.selectionBar.isVisible = selecting
        binding.selectionCount.text = getString(R.string.person_detail_selected, selected.size)
    }

    private fun toggleSelection(mediaId: Long) {
        if (!selected.add(mediaId)) selected.remove(mediaId)
        selecting = selected.isNotEmpty()
        render()
    }

    private fun exitSelection() {
        selecting = false
        selected.clear()
        render()
    }

    private fun openViewer(item: MediaItem) {
        val index = items.indexOfFirst { it.uri == item.uri }.coerceAtLeast(0)
        val intent = ViewerLauncher.createIntent(
            this,
            items.map { it.uri },
            index,
            item.displayName ?: ""
        ) ?: return
        try {
            viewerLauncher.launch(intent)
        } catch (e: Exception) {
            snackbar(getString(R.string.person_detail_load_failed))
        }
    }

    // ---------------------------------------------------------------------
    // 操作
    // ---------------------------------------------------------------------

    private fun showRenameDialog() {
        val current = person ?: return
        val density = resources.displayMetrics.density
        val input = EditText(this).apply {
            setText(current.name)
            setSelection(text.length)
            hint = getString(R.string.organize_person_rename_hint)
            setSingleLine()
            setPadding(
                (24 * density).toInt(),
                (8 * density).toInt(),
                (24 * density).toInt(),
                (8 * density).toInt()
            )
        }
        MaterialAlertDialogBuilder(this)
            .setTitle(R.string.organize_person_rename_title)
            .setView(input)
            .setPositiveButton(R.string.action_save) { _, _ ->
                val newName = input.text.toString()
                mutationJob?.cancel()
                mutationJob = lifecycleScope.launch {
                    val ok = withContext(Dispatchers.IO) {
                        organizer.renamePerson(personId, newName).also { success ->
                            if (success) organizer.refreshCachedPersonAlbums()
                        }
                    }
                    if (ok) {
                        changed = true
                        setResult(RESULT_OK)
                        loadPerson()
                    } else {
                        snackbar(getString(R.string.organize_person_rename_failed))
                    }
                }
            }
            .setNegativeButton(R.string.action_cancel, null)
            .show()
    }

    private fun showMoveDialog() {
        val ids = selected.toList()
        if (ids.isEmpty()) return
        mutationJob?.cancel()
        mutationJob = lifecycleScope.launch {
            val people = try {
                withContext(Dispatchers.IO) { organizer.loadPeople() }
            } catch (e: CancellationException) {
                throw e
            } catch (e: Exception) {
                emptyList()
            }
            if (isFinishing || isDestroyed) return@launch
            val candidates = people.filter { it.id != personId }.sortedBy { it.id }
            val labels = ArrayList<String>(candidates.size + 1)
            for (candidate in candidates) {
                labels.add("${candidate.name}（${candidate.mediaIds.size} 张）")
            }
            labels.add(getString(R.string.person_detail_move_new))
            MaterialAlertDialogBuilder(this@PersonDetailActivity)
                .setTitle(R.string.person_detail_move_title)
                .setItems(labels.toTypedArray()) { _, which ->
                    if (which in candidates.indices) {
                        performMove(ids, candidates[which].id)
                    } else {
                        performMoveToNewPerson(ids)
                    }
                }
                .setNegativeButton(R.string.action_cancel, null)
                .show()
        }
    }

    private fun performMove(ids: List<Long>, targetPersonId: Long) {
        mutationJob?.cancel()
        mutationJob = lifecycleScope.launch {
            val realIds = ids.filter { it > 0L }
            val externalUris = ids.mapNotNull { externalUrisById[it] }
            val ok = withContext(Dispatchers.IO) {
                var success = true
                if (realIds.isNotEmpty()) {
                    success = organizer.movePersonMedia(realIds, personId, targetPersonId) && success
                }
                if (externalUris.isNotEmpty()) {
                    success = organizer.moveExternalPersonMedia(
                        externalUris,
                        personId,
                        targetPersonId
                    ) && success
                }
                if (success) organizer.refreshCachedPersonAlbums()
                success
            }
            if (ok) {
                changed = true
                setResult(RESULT_OK)
                snackbar(getString(R.string.person_detail_move_done, ids.size))
                exitSelection()
                loadPerson()
            } else {
                snackbar(getString(R.string.person_detail_move_failed))
            }
        }
    }

    private fun performMoveToNewPerson(ids: List<Long>) {
        mutationJob?.cancel()
        mutationJob = lifecycleScope.launch {
            val realIds = ids.filter { it > 0L }
            val externalUris = ids.mapNotNull { externalUrisById[it] }
            val newId = withContext(Dispatchers.IO) {
                organizer.movePersonMediaToNewPerson(
                    mediaIds = realIds,
                    fromPersonId = personId,
                    externalMediaUris = externalUris
                ).also { created ->
                    if (created != null) organizer.refreshCachedPersonAlbums()
                }
            }
            if (newId != null) {
                changed = true
                setResult(RESULT_OK)
                snackbar(getString(R.string.person_detail_move_done, ids.size))
                exitSelection()
                loadPerson()
            } else {
                snackbar(getString(R.string.person_detail_move_failed))
            }
        }
    }

    private fun confirmRemoveSelected() {
        val ids = selected.toList()
        if (ids.isEmpty()) return
        val name = person?.name ?: getString(R.string.person_detail_title)
        MaterialAlertDialogBuilder(this)
            .setTitle(R.string.person_detail_remove_title)
            .setMessage(getString(R.string.person_detail_remove_message, ids.size, name))
            .setPositiveButton(R.string.person_detail_remove) { _, _ ->
                performRemove(ids)
            }
            .setNegativeButton(R.string.action_cancel, null)
            .show()
    }

    private fun performRemove(ids: List<Long>) {
        mutationJob?.cancel()
        mutationJob = lifecycleScope.launch {
            val realIds = ids.filter { it > 0L }
            val externalUris = ids.mapNotNull { externalUrisById[it] }
            val ok = withContext(Dispatchers.IO) {
                var success = true
                if (realIds.isNotEmpty()) {
                    success = organizer.removePersonMedia(realIds, personId) && success
                }
                if (externalUris.isNotEmpty()) {
                    success = organizer.removeExternalPersonMedia(externalUris, personId) && success
                }
                if (success) organizer.refreshCachedPersonAlbums()
                success
            }
            if (ok) {
                changed = true
                setResult(RESULT_OK)
                snackbar(getString(R.string.person_detail_remove_done, ids.size))
                exitSelection()
                loadPerson()
            } else {
                snackbar(getString(R.string.person_detail_remove_failed))
            }
        }
    }

    private fun addExternalPhotos(uris: List<Uri>) {
        if (uris.isEmpty()) return
        val persisted = ArrayList<String>(uris.size)
        var failed = 0
        for (uri in uris) {
            try {
                contentResolver.takePersistableUriPermission(
                    uri,
                    Intent.FLAG_GRANT_READ_URI_PERMISSION
                )
                persisted.add(uri.toString())
            } catch (e: Exception) {
                failed++
            }
        }
        if (persisted.isEmpty()) {
            snackbar(getString(R.string.person_detail_external_permission_failed))
            return
        }
        mutationJob?.cancel()
        mutationJob = lifecycleScope.launch {
            val ok = withContext(Dispatchers.IO) {
                organizer.addExternalPersonMedia(personId, persisted).also { success ->
                    if (success) organizer.refreshCachedPersonAlbums()
                }
            }
            if (ok) {
                changed = true
                setResult(RESULT_OK)
                snackbar(getString(R.string.person_detail_external_added, persisted.size))
                if (failed > 0) {
                    snackbar(getString(R.string.person_detail_external_partial, failed))
                }
                loadPerson()
            } else {
                snackbar(getString(R.string.person_detail_external_failed))
            }
        }
    }

    private fun finishWithResult() {
        if (changed) setResult(RESULT_OK)
        finish()
    }

    private fun snackbar(message: String) {
        Snackbar.make(binding.root, message, Snackbar.LENGTH_LONG).show()
    }

    companion object {
        private const val EXTRA_PERSON_ID = "com.lumacraft.gallery.extra.PERSON_ID"

        fun intent(context: Context, personId: Long): Intent =
            Intent(context, PersonDetailActivity::class.java).apply {
                putExtra(EXTRA_PERSON_ID, personId)
            }
    }
}
