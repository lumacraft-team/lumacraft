package com.lumacraft.gallery.editor

import android.app.Application
import android.graphics.Bitmap
import android.net.Uri
import android.provider.OpenableColumns
import androidx.lifecycle.AndroidViewModel
import androidx.lifecycle.viewModelScope
import com.lumacraft.shared.interop.InteropContract
import com.lumacraft.shared.lut.Lut3D
import com.lumacraft.shared.lut.LutInfo
import com.lumacraft.shared.lut.LutLoadResult
import com.lumacraft.shared.lut.LutRepository
import com.lumacraft.shared.media.MediaStoreRepository
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.channels.BufferOverflow
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.delay
import kotlinx.coroutines.ensureActive
import kotlinx.coroutines.flow.MutableSharedFlow
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.SharedFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asSharedFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.update
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import java.text.SimpleDateFormat
import java.util.Date
import java.util.Locale

data class EditorUiState(
    val loading: Boolean = true,
    val loadError: String? = null,
    val previewBitmap: Bitmap? = null,
    val rendering: Boolean = false,
    val recipe: EditRecipe = EditRecipe(),
    val lutItems: List<EditorLutItem> = emptyList(),
    val lutThumbnails: Map<String, Bitmap> = emptyMap(),
    val saving: Boolean = false,
    val saveMessage: String = "",
    val autoGradeLoading: Boolean = false,
    /** 每次外部载入配方/自动调色应用后递增，UI 据此同步滑杆与曲线。 */
    val controlsRevision: Int = 0
)

sealed class EditorEvent {
    data class Saved(val sampled: Boolean) : EditorEvent()
    data class Error(val message: String) : EditorEvent()
    data class Message(val message: String) : EditorEvent()
    data class Suggestions(val suggestions: List<AutoGradeSuggestion>) : EditorEvent()
}

/**
 * 编辑器 ViewModel：预览渲染、LUT 目录与缩略图、Log/曲线/美化、自动调色建议、导出。
 *
 * 线程模型：
 * - 所有 Bitmap 解码/渲染/LUT 生成在 Dispatchers.Default 或 IO；
 * - 预览请求 120ms 防抖并取消上一轮渲染（滑杆拖动不堆积任务）；
 * - 导出在独立 Job 中执行，可取消；取消/异常都会回收 Bitmap。
 */
class EditorViewModel(application: Application) : AndroidViewModel(application) {

    private val repository = MediaStoreRepository(application)
    private val lutRepository = LutRepository(application)

    private val _state = MutableStateFlow(EditorUiState())
    val state: StateFlow<EditorUiState> = _state.asStateFlow()

    private val _events = MutableSharedFlow<EditorEvent>(
        replay = 0,
        extraBufferCapacity = 4,
        onBufferOverflow = BufferOverflow.DROP_OLDEST
    )
    val events: SharedFlow<EditorEvent> = _events.asSharedFlow()

    private var uriString: String? = null
    private var previewSource: Bitmap? = null
    private var activeLut: Lut3D? = null
    private var activeLogLut: Lut3D? = null

    private var lutToken = 0
    private var renderJob: Job? = null
    private var saveJob: Job? = null
    private var thumbnailsJob: Job? = null
    private var initialized = false

    /**
     * 初始化：解码预览、加载 LUT 目录、应用相机传来的预设。
     * 旋转后重复调用会被忽略（ViewModel 保留状态）。
     */
    fun initialize(uri: String, presetId: String?, initialStrength: Float) {
        if (initialized) return
        initialized = true
        uriString = uri
        viewModelScope.launch {
            _state.update { it.copy(loading = true, loadError = null) }
            try {
                val parsed = try {
                    Uri.parse(uri)
                } catch (e: Exception) {
                    null
                }
                if (parsed == null) {
                    _state.update {
                        it.copy(loading = false, loadError = "无效的媒体地址")
                    }
                    return@launch
                }
                val preview = BitmapLoader.decodePreview(
                    getApplication<Application>(),
                    parsed,
                    PREVIEW_MAX_DIMENSION
                )
                if (preview == null) {
                    _state.update {
                        it.copy(loading = false, loadError = "无法打开这张照片，可能已损坏或没有访问权限")
                    }
                    return@launch
                }
                previewSource = preview
                val presetDef = EditorLuts.findBySharedId(presetId) ?: EditorLuts.find(presetId)
                val initialRecipe = EditRecipe(
                    lutId = presetDef?.let { "$BUILTIN_PREFIX${it.id}" },
                    lutStrength = if (initialStrength.isFinite()) {
                        initialStrength.coerceIn(0f, 1f)
                    } else {
                        1f
                    }
                )
                _state.update {
                    it.copy(
                        loading = false,
                        previewBitmap = preview,
                        recipe = initialRecipe,
                        controlsRevision = it.controlsRevision + 1
                    )
                }
                val items = loadLutItems()
                _state.update { it.copy(lutItems = items) }
                launchThumbnailPreparation(items)
                if (presetDef != null) {
                    selectLut("$BUILTIN_PREFIX${presetDef.id}")
                } else {
                    schedulePreview()
                }
            } catch (e: CancellationException) {
                throw e
            } catch (e: Exception) {
                _state.update {
                    it.copy(loading = false, loadError = e.message ?: "加载照片失败")
                }
            }
        }
    }

    // ---------------------------------------------------------------------
    // LUT
    // ---------------------------------------------------------------------

    fun selectLut(id: String?) {
        if (id.isNullOrBlank()) {
            lutToken++
            activeLut = null
            _state.update { it.copy(recipe = it.recipe.copy(lutId = null, lutStrength = 1f)) }
            schedulePreview()
            return
        }
        val item = findLutItem(id)
        if (item == null) {
            _events.tryEmit(EditorEvent.Message("未知滤镜：$id"))
            return
        }
        val token = ++lutToken
        activeLut = null
        viewModelScope.launch {
            val (lut, error) = loadLutForItem(item)
            if (token != lutToken) return@launch
            if (lut == null) {
                _events.emit(EditorEvent.Error(error ?: "滤镜加载失败"))
                return@launch
            }
            activeLut = lut
            _state.update { it.copy(recipe = it.recipe.copy(lutId = item.id)) }
            schedulePreview()
        }
    }

    fun setLutStrength(value: Float) {
        val strength = if (value.isFinite()) value.coerceIn(0f, 1f) else 1f
        _state.update { it.copy(recipe = it.recipe.copy(lutStrength = strength)) }
        schedulePreview()
    }

    fun setAdjustments(transform: (AdjustmentSettings) -> AdjustmentSettings) {
        _state.update {
            it.copy(recipe = it.recipe.copy(adjustments = transform(it.recipe.adjustments).sanitized()))
        }
        schedulePreview()
    }

    fun setBeautify(transform: (BeautifySettings) -> BeautifySettings) {
        _state.update {
            it.copy(recipe = it.recipe.copy(beautify = transform(it.recipe.beautify).sanitized()))
        }
        schedulePreview()
    }

    fun setLogProfile(profile: LogProfile) {
        if (_state.value.recipe.logProfile == profile) return
        _state.update { it.copy(recipe = it.recipe.copy(logProfile = profile)) }
        if (profile == LogProfile.NONE) {
            activeLogLut = null
            schedulePreview()
            return
        }
        viewModelScope.launch {
            val lut = withContext(Dispatchers.Default) { LogProfiles.generate(profile) }
            if (_state.value.recipe.logProfile != profile) return@launch
            activeLogLut = lut
            schedulePreview()
        }
    }

    fun setLogStrength(value: Float) {
        val strength = if (value.isFinite()) value.coerceIn(0f, 1f) else 0.8f
        _state.update { it.copy(recipe = it.recipe.copy(logStrength = strength)) }
        schedulePreview()
    }

    fun updateCurve(channel: CurveChannel, points: List<CurvePoint>) {
        _state.update {
            it.copy(recipe = it.recipe.copy(curves = it.recipe.curves.withPoints(channel, points)))
        }
        schedulePreview()
    }

    fun resetCurve(channel: CurveChannel) {
        updateCurve(channel, CurveSet.IDENTITY_POINTS)
    }

    fun refreshLutCatalog() {
        viewModelScope.launch {
            val items = loadLutItems()
            _state.update { it.copy(lutItems = items) }
            launchThumbnailPreparation(items)
        }
    }

    /** 导入 .cube：先完整解析再落盘（由 LutRepository 保证），失败仅提示。 */
    fun importCube(uri: Uri) {
        viewModelScope.launch {
            try {
                when (val result = lutRepository.importCube(uri)) {
                    is LutLoadResult.Success -> {
                        _events.emit(EditorEvent.Message("已导入 LUT：${result.info.displayName}"))
                        val items = loadLutItems()
                        _state.update { it.copy(lutItems = items) }
                        launchThumbnailPreparation(items)
                        selectLut(result.info.id)
                    }

                    is LutLoadResult.Failure -> {
                        _events.emit(EditorEvent.Message("LUT 导入失败：${result.message}"))
                    }
                }
            } catch (e: CancellationException) {
                throw e
            } catch (e: Exception) {
                _events.emit(EditorEvent.Message("LUT 导入失败：${e.message ?: "未知错误"}"))
            }
        }
    }

    // ---------------------------------------------------------------------
    // 配方 / 自动调色
    // ---------------------------------------------------------------------

    fun applyRecipe(newRecipe: EditRecipe) {
        var safe = newRecipe.sanitized()
        // 兼容旧配方里的裸预设 id（如 "film"）。
        val rawId = safe.lutId
        if (rawId != null && !rawId.startsWith(BUILTIN_PREFIX) &&
            !rawId.startsWith("user:") && !rawId.startsWith("asset:") &&
            !rawId.startsWith("preset:")
        ) {
            if (EditorLuts.find(rawId) != null) {
                safe = safe.copy(lutId = "$BUILTIN_PREFIX$rawId")
            }
        }
        val token = ++lutToken
        activeLut = null
        activeLogLut = null
        _state.update {
            it.copy(recipe = safe, controlsRevision = it.controlsRevision + 1)
        }
        viewModelScope.launch {
            try {
                val lutId = safe.lutId
                var item = if (lutId != null) findLutItem(lutId) else null
                if (lutId != null && item == null) {
                    // 配方可能来自另一台设备，目录里还没有对应 LUT：刷新后再找一次。
                    val items = loadLutItems()
                    _state.update { it.copy(lutItems = items) }
                    launchThumbnailPreparation(items)
                    item = items.firstOrNull { it.id == lutId }
                }
                if (item != null) {
                    val (lut, error) = loadLutForItem(item)
                    if (token != lutToken) return@launch
                    if (lut != null) {
                        activeLut = lut
                    } else if (error != null) {
                        _events.tryEmit(EditorEvent.Message("$error，已按原样预览"))
                    }
                } else if (lutId != null) {
                    _events.tryEmit(EditorEvent.Message("配方中的滤镜不可用，已按原样预览"))
                }
                if (safe.logProfile != LogProfile.NONE) {
                    val logLut = withContext(Dispatchers.Default) {
                        LogProfiles.generate(safe.logProfile)
                    }
                    if (token != lutToken) return@launch
                    if (_state.value.recipe.logProfile == safe.logProfile) {
                        activeLogLut = logLut
                    }
                }
                schedulePreview()
            } catch (e: CancellationException) {
                throw e
            } catch (e: Exception) {
                _events.tryEmit(EditorEvent.Message("应用配方失败：${e.message ?: "未知错误"}"))
            }
        }
    }

    fun applySuggestion(suggestion: AutoGradeSuggestion) {
        val current = _state.value.recipe
        val target = current.copy(
            adjustments = suggestion.adjustments.sanitized(),
            lutId = suggestion.lutId?.let { "$BUILTIN_PREFIX$it" } ?: current.lutId
        )
        applyRecipe(target)
        _events.tryEmit(EditorEvent.Message("已应用「${suggestion.name}」"))
    }

    fun requestAutoGrade() {
        val source = previewSource
        if (source == null || source.isRecycled) {
            _events.tryEmit(EditorEvent.Message("预览尚未就绪"))
            return
        }
        if (_state.value.autoGradeLoading) return
        _state.update { it.copy(autoGradeLoading = true) }
        viewModelScope.launch {
            try {
                val suggestions = AutoGradeEngine.analyze(source)
                if (suggestions.isEmpty()) {
                    _events.emit(EditorEvent.Message("当前照片没有可用的自动调色建议"))
                } else {
                    _events.emit(EditorEvent.Suggestions(suggestions))
                }
            } catch (e: CancellationException) {
                throw e
            } catch (e: Exception) {
                _events.tryEmit(EditorEvent.Message("自动调色分析失败：${e.message ?: "未知错误"}"))
            } finally {
                _state.update { it.copy(autoGradeLoading = false) }
            }
        }
    }

    // ---------------------------------------------------------------------
    // 导出
    // ---------------------------------------------------------------------

    fun save() {
        if (saveJob?.isActive == true) return
        val sourceUri = uriString?.let {
            try {
                Uri.parse(it)
            } catch (e: Exception) {
                null
            }
        } ?: return
        if (_state.value.loading) return

        saveJob = viewModelScope.launch {
            var sourceBitmap: Bitmap? = null
            var output: Bitmap? = null
            try {
                _state.update { it.copy(saving = true, saveMessage = "正在读取原图…") }
                val application = getApplication<Application>()
                val maxPixels = BitmapLoader.maxExportPixels(application)
                val decoded = BitmapLoader.decodeForExport(application, sourceUri, maxPixels)
                    ?: throw IllegalStateException("无法读取原图")
                sourceBitmap = decoded.bitmap
                _state.update {
                    it.copy(
                        saveMessage = if (decoded.sampled) {
                            "原图过大，已按内存上限缩放，正在应用调色…"
                        } else {
                            "正在应用调色…"
                        }
                    )
                }
                val recipeSnapshot = _state.value.recipe
                val lut = ensureActiveLut()
                val logLut = if (recipeSnapshot.logProfile != LogProfile.NONE) {
                    activeLogLut ?: withContext(Dispatchers.Default) {
                        LogProfiles.generate(recipeSnapshot.logProfile)
                    }
                } else {
                    null
                }
                currentCoroutineContext().ensureActive()
                val rendered = withContext(Dispatchers.Default) {
                    EditPipeline.render(sourceBitmap, recipeSnapshot, lut, logLut)
                }
                output = rendered
                _state.update { it.copy(saveMessage = "正在写入照片库…") }
                val displayName = buildExportDisplayName(sourceUri)
                val savedUri = repository.saveBitmap(
                    rendered,
                    displayName,
                    InteropContract.SAVE_RELATIVE_PATH,
                    "image/jpeg",
                    EXPORT_QUALITY
                )
                if (savedUri == null) {
                    throw IllegalStateException("写入 MediaStore 失败（存储空间不足或无权限）")
                }
                _state.update { it.copy(saving = false, saveMessage = "") }
                _events.emit(EditorEvent.Saved(decoded.sampled))
            } catch (e: CancellationException) {
                _state.update { it.copy(saving = false, saveMessage = "") }
                _events.tryEmit(EditorEvent.Message("已取消导出"))
                throw e
            } catch (oom: OutOfMemoryError) {
                _state.update { it.copy(saving = false, saveMessage = "") }
                _events.emit(EditorEvent.Error("内存不足，无法导出这张照片；可尝试降低分辨率或关闭其他应用"))
            } catch (e: Exception) {
                _state.update { it.copy(saving = false, saveMessage = "") }
                _events.emit(EditorEvent.Error("保存失败：${e.message ?: "未知错误"}"))
            } finally {
                output?.let { if (!it.isRecycled) it.recycle() }
                sourceBitmap?.let { if (!it.isRecycled) it.recycle() }
            }
        }
    }

    fun cancelSave() {
        saveJob?.cancel()
    }

    // ---------------------------------------------------------------------
    // 预览渲染
    // ---------------------------------------------------------------------

    private fun schedulePreview() {
        val source = previewSource ?: return
        renderJob?.cancel()
        renderJob = viewModelScope.launch {
            delay(PREVIEW_DEBOUNCE_MS)
            val snapshot = _state.value.recipe
            val lut = activeLut
            val logLut = activeLogLut
            _state.update { it.copy(rendering = true) }
            try {
                val output = withContext(Dispatchers.Default) {
                    EditPipeline.render(source, snapshot, lut, logLut)
                }
                _state.update { current ->
                    current.copy(previewBitmap = output, rendering = false)
                }
            } catch (e: CancellationException) {
                _state.update { it.copy(rendering = false) }
                throw e
            } catch (oom: OutOfMemoryError) {
                _state.update { it.copy(rendering = false) }
                _events.tryEmit(EditorEvent.Error("内存不足，无法生成预览"))
            } catch (e: Exception) {
                _state.update { it.copy(rendering = false) }
                _events.tryEmit(EditorEvent.Error("预览渲染失败：${e.message ?: "未知错误"}"))
            }
        }
    }

    // ---------------------------------------------------------------------
    // 内部辅助
    // ---------------------------------------------------------------------

    private fun launchThumbnailPreparation(items: List<EditorLutItem>) {
        val source = previewSource ?: return
        thumbnailsJob?.cancel()
        thumbnailsJob = viewModelScope.launch(Dispatchers.Default) {
            val small = try {
                Bitmap.createScaledBitmap(source, THUMB_SIZE, THUMB_SIZE, true)
            } catch (e: Exception) {
                return@launch
            } catch (o: OutOfMemoryError) {
                return@launch
            }
            try {
                val result = HashMap<String, Bitmap>()
                for (item in items) {
                    ensureActive()
                    val def = item.builtIn ?: continue
                    val lut = try {
                        EditorLuts.previewLut(def)
                    } catch (e: Exception) {
                        null
                    } ?: continue
                    val thumb = try {
                        lut.applyToBitmap(small, 1f)
                    } catch (e: Exception) {
                        null
                    } catch (o: OutOfMemoryError) {
                        null
                    }
                    if (thumb != null) result[item.id] = thumb
                }
                _state.update { it.copy(lutThumbnails = result) }
            } finally {
                if (small !== source && !small.isRecycled) small.recycle()
            }
        }
    }

    private suspend fun loadLutItems(): List<EditorLutItem> {
        val builtIns = EditorLuts.all.map { builtInItem(it) }
        val userItems = try {
            lutRepository.listLuts()
                .filter { it.source != LutInfo.LutSource.BUILT_IN }
                .map { info ->
                    EditorLutItem(
                        id = info.id,
                        name = info.displayName,
                        categoryLabel = "我的",
                        info = info
                    )
                }
        } catch (e: CancellationException) {
            throw e
        } catch (e: Exception) {
            emptyList()
        }
        return builtIns + userItems
    }

    private fun builtInItem(def: EditorLutDef): EditorLutItem = EditorLutItem(
        id = "$BUILTIN_PREFIX${def.id}",
        name = def.name,
        categoryLabel = def.category.label,
        builtIn = def
    )

    private fun findLutItem(id: String): EditorLutItem? {
        _state.value.lutItems.firstOrNull { it.id == id }?.let { return it }
        val def = if (id.startsWith(BUILTIN_PREFIX)) {
            EditorLuts.find(id.removePrefix(BUILTIN_PREFIX))
        } else {
            EditorLuts.find(id)
        }
        return def?.let { builtInItem(it) }
    }

    private suspend fun loadLutForItem(item: EditorLutItem): Pair<Lut3D?, String?> {
        item.builtIn?.let { def ->
            return withContext(Dispatchers.Default) { EditorLuts.fullLut(def) } to null
        }
        val info = item.info ?: return null to "滤镜信息缺失"
        return when (val result = lutRepository.load(info)) {
            is LutLoadResult.Success -> result.lut to null
            is LutLoadResult.Failure -> null to result.message
        }
    }

    private suspend fun ensureActiveLut(): Lut3D? {
        val id = _state.value.recipe.lutId ?: return null
        activeLut?.let { return it }
        var item = findLutItem(id)
        if (item == null) {
            val items = loadLutItems()
            _state.update { it.copy(lutItems = items) }
            item = items.firstOrNull { it.id == id }
        }
        if (item == null) {
            _events.tryEmit(EditorEvent.Message("所选 LUT 不存在，已按原样导出"))
            return null
        }
        val (lut, error) = loadLutForItem(item)
        if (lut == null) {
            _events.tryEmit(EditorEvent.Message("${error ?: "LUT 加载失败"}，已按原样导出"))
        }
        return lut
    }

    private fun buildExportDisplayName(uri: Uri): String {
        val raw = try {
            getApplication<Application>().contentResolver.query(
                uri,
                arrayOf(OpenableColumns.DISPLAY_NAME),
                null,
                null,
                null
            )?.use { cursor ->
                if (cursor.moveToFirst()) cursor.getString(0) else null
            }
        } catch (e: Exception) {
            null
        } ?: uri.lastPathSegment ?: "LumaCraft"
        val base = raw.substringBeforeLast('.')
            .ifBlank { "LumaCraft" }
            .take(60)
        val stamp = SimpleDateFormat("yyyyMMdd_HHmmss", Locale.US).format(Date())
        return "${base}_LumaCraft_$stamp.jpg"
    }

    override fun onCleared() {
        renderJob?.cancel()
        saveJob?.cancel()
        thumbnailsJob?.cancel()
        previewSource?.let { if (!it.isRecycled) it.recycle() }
        previewSource = null
        val preview = _state.value.previewBitmap
        if (preview != null && preview !== previewSource && !preview.isRecycled) {
            preview.recycle()
        }
        _state.value.lutThumbnails.values.forEach { if (!it.isRecycled) it.recycle() }
        super.onCleared()
    }

    companion object {
        const val BUILTIN_PREFIX = "builtin:"
        private const val PREVIEW_MAX_DIMENSION = 1600
        private const val PREVIEW_DEBOUNCE_MS = 120L
        private const val THUMB_SIZE = 96
        private const val EXPORT_QUALITY = 95
    }
}
