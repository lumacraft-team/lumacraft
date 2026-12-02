package com.lumacraft.gallery.editor

import android.content.Context
import android.content.Intent
import android.graphics.Bitmap
import android.os.Bundle
import android.view.Gravity
import android.widget.EditText
import android.widget.FrameLayout
import android.widget.LinearLayout
import android.widget.TextView
import android.widget.Toast
import androidx.activity.result.contract.ActivityResultContracts
import androidx.activity.viewModels
import androidx.appcompat.app.AlertDialog
import androidx.appcompat.app.AppCompatActivity
import androidx.core.view.isVisible
import androidx.lifecycle.Lifecycle
import androidx.lifecycle.lifecycleScope
import androidx.lifecycle.repeatOnLifecycle
import androidx.recyclerview.widget.LinearLayoutManager
import com.google.android.material.button.MaterialButton
import com.google.android.material.chip.Chip
import com.google.android.material.dialog.MaterialAlertDialogBuilder
import com.google.android.material.slider.Slider
import com.google.android.material.snackbar.Snackbar
import com.google.android.material.tabs.TabLayout
import com.lumacraft.gallery.R
import com.lumacraft.gallery.databinding.ActivityEditorBinding
import com.lumacraft.gallery.databinding.DialogProgressBinding
import com.lumacraft.gallery.util.Formatters
import com.lumacraft.shared.interop.InteropContract
import kotlinx.coroutines.launch
import java.util.Locale
import kotlin.math.abs
import kotlin.math.roundToInt

/**
 * 专业编辑器：滤镜 / 调色 / Log 还原 / 曲线，自动调色建议、配方、全分辨率副本导出。
 *
 * 预览以 1600px 采样图渲染并防抖；导出时按内存上限解码原图，
 * 在 IO/Default 线程烘焙并通过 MediaStore（IS_PENDING）保存副本，不覆盖原图。
 */
class EditorActivity : AppCompatActivity() {

    private lateinit var binding: ActivityEditorBinding
    private val viewModel: EditorViewModel by viewModels()
    private lateinit var lutAdapter: LutPreviewAdapter
    private val recipeStore by lazy { RecipeStore(this) }

    private val adjustBindings = ArrayList<SliderBinding>()
    private val beautifyBindings = ArrayList<SliderBinding>()

    private val lutPrefs by lazy { getSharedPreferences(LUT_PREFS_NAME, MODE_PRIVATE) }
    private var recentLutIds: List<String> = emptyList()
    private var favoriteLutIds: Set<String> = emptySet()

    private var currentCategory = "全部"
    private var currentCurveChannel = CurveChannel.LUMA
    private var suppressCategoryCallback = false
    private var suppressLogChipCallback = false
    private var suppressCurveChipCallback = false

    private var lastRevision = -1
    private var lastPreviewBitmap: Bitmap? = null
    private var lastLutSignature: String? = null
    private var lastError: String? = null

    private var saveDialog: AlertDialog? = null
    private var saveDialogBinding: DialogProgressBinding? = null

    private val importLutLauncher = registerForActivityResult(
        ActivityResultContracts.OpenDocument()
    ) { uri ->
        if (uri != null) {
            try {
                contentResolver.takePersistableUriPermission(
                    uri,
                    Intent.FLAG_GRANT_READ_URI_PERMISSION
                )
            } catch (e: Exception) {
                // 部分文件提供方不支持持久化授权；本次读取仍可用。
            }
            viewModel.importCube(uri)
        }
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        binding = ActivityEditorBinding.inflate(layoutInflater)
        setContentView(binding.root)

        val uri = intent.getStringExtra(EXTRA_URI)
        if (uri.isNullOrBlank()) {
            toast("缺少要编辑的图片地址")
            finish()
            return
        }

        loadLutPreferences()
        setupToolbar()
        setupTabs()
        setupFilterPanel()
        setupAdjustPanel()
        setupLogPanel()
        setupCurvePanel()
        observe()

        val presetId = intent.getStringExtra(EXTRA_PRESET_ID)
            ?: intent.getStringExtra(InteropContract.EXTRA_LUT_ID)
        val strength = if (intent.hasExtra(EXTRA_STRENGTH)) {
            intent.getFloatExtra(EXTRA_STRENGTH, 1f)
        } else {
            intent.getFloatExtra(InteropContract.EXTRA_LUT_STRENGTH, 1f)
        }
        viewModel.initialize(uri, presetId, strength)
    }

    override fun onDestroy() {
        dismissSaveDialog()
        super.onDestroy()
    }

    // ---------------------------------------------------------------------
    // 初始化
    // ---------------------------------------------------------------------

    private fun setupToolbar() {
        binding.toolbar.setNavigationOnClickListener { finish() }
        binding.toolbar.inflateMenu(R.menu.menu_editor)
        binding.toolbar.setOnMenuItemClickListener { item ->
            when (item.itemId) {
                R.id.action_auto -> {
                    viewModel.requestAutoGrade()
                    true
                }
                R.id.action_recipe -> {
                    showRecipeMenu()
                    true
                }
                R.id.action_save -> {
                    viewModel.save()
                    true
                }
                else -> false
            }
        }
    }

    private fun setupTabs() {
        binding.tabs.addTab(binding.tabs.newTab().setText(R.string.editor_tab_filter))
        binding.tabs.addTab(binding.tabs.newTab().setText(R.string.editor_tab_adjust))
        binding.tabs.addTab(binding.tabs.newTab().setText(R.string.editor_tab_log))
        binding.tabs.addTab(binding.tabs.newTab().setText(R.string.editor_tab_curve))
        binding.tabs.addOnTabSelectedListener(object : TabLayout.OnTabSelectedListener {
            override fun onTabSelected(tab: TabLayout.Tab) {
                showPanel(tab.position)
            }

            override fun onTabUnselected(tab: TabLayout.Tab) = Unit

            override fun onTabReselected(tab: TabLayout.Tab) = Unit
        })
        showPanel(0)
    }

    private fun showPanel(index: Int) {
        binding.filterPanel.isVisible = index == 0
        binding.adjustPanel.isVisible = index == 1
        binding.logPanel.isVisible = index == 2
        binding.curvePanel.isVisible = index == 3
    }

    private fun setupFilterPanel() {
        lutAdapter = LutPreviewAdapter(
            onClick = { entry ->
                viewModel.selectLut(entry.id)
                recordRecentLut(entry.id)
            },
            onLongClick = { entry -> toggleFavoriteLut(entry) }
        )
        binding.lutRecycler.layoutManager =
            LinearLayoutManager(this, LinearLayoutManager.HORIZONTAL, false)
        binding.lutRecycler.adapter = lutAdapter

        buildCategoryChips()

        binding.lutStrengthSlider.addOnChangeListener { _, value, fromUser ->
            binding.lutStrengthLabel.text =
                getString(R.string.editor_strength, Formatters.percent(value))
            if (fromUser) viewModel.setLutStrength(value)
        }
        binding.lutStrengthLabel.text =
            getString(R.string.editor_strength, Formatters.percent(binding.lutStrengthSlider.value))

        binding.importLutButton.setOnClickListener {
            try {
                importLutLauncher.launch(arrayOf("*/*"))
            } catch (e: Exception) {
                toast("无法打开文件选择器：${e.message ?: "未知错误"}")
            }
        }
    }

    private fun buildCategoryChips() {
        val labels = ArrayList<String>(LutCategory.values().size + 4)
        labels.add("全部")
        labels.add("最近")
        labels.add("收藏")
        for (category in LutCategory.values()) labels.add(category.label)
        labels.add("我的")
        for (label in labels) {
            val chip = Chip(this).apply {
                text = label
                isCheckable = true
                isChecked = label == "全部"
                textSize = 12f
                chipMinHeight = dp(30).toFloat()
            }
            chip.setOnCheckedChangeListener { _, checked ->
                if (checked && !suppressCategoryCallback) {
                    currentCategory = label
                    renderLutList(viewModel.state.value, force = true)
                }
            }
            binding.lutCategories.addView(chip)
        }
    }

    private fun setupAdjustPanel() {
        addAdjust("曝光", -2f, 2f, ::formatEv, { it.adjustments.exposure }) { settings, value ->
            settings.copy(exposure = value)
        }
        addAdjust("对比度", -100f, 100f, ::formatSigned, { it.adjustments.contrast }) { settings, value ->
            settings.copy(contrast = value)
        }
        addAdjust("高光", -100f, 100f, ::formatSigned, { it.adjustments.highlights }) { settings, value ->
            settings.copy(highlights = value)
        }
        addAdjust("阴影", -100f, 100f, ::formatSigned, { it.adjustments.shadows }) { settings, value ->
            settings.copy(shadows = value)
        }
        addAdjust("色温", -100f, 100f, ::formatSigned, { it.adjustments.temperature }) { settings, value ->
            settings.copy(temperature = value)
        }
        addAdjust("色调", -100f, 100f, ::formatSigned, { it.adjustments.tint }) { settings, value ->
            settings.copy(tint = value)
        }
        addAdjust("饱和度", -100f, 100f, ::formatSigned, { it.adjustments.saturation }) { settings, value ->
            settings.copy(saturation = value)
        }
        addAdjust("自然饱和度", -100f, 100f, ::formatSigned, { it.adjustments.vibrance }) { settings, value ->
            settings.copy(vibrance = value)
        }
        addAdjust("清晰度", 0f, 100f, ::formatPercent, { it.adjustments.clarity }) { settings, value ->
            settings.copy(clarity = value)
        }
        addAdjust("暗角", 0f, 100f, ::formatPercent, { it.adjustments.vignette }) { settings, value ->
            settings.copy(vignette = value)
        }
        addAdjust("颗粒", 0f, 100f, ::formatPercent, { it.adjustments.grain }) { settings, value ->
            settings.copy(grain = value)
        }

        addBeautify("柔肤", { it.beautify.smoothing }) { settings, value ->
            settings.copy(smoothing = value)
        }
        addBeautify("提亮", { it.beautify.brighten }) { settings, value ->
            settings.copy(brighten = value)
        }
        addBeautify("暖肤", { it.beautify.warmth }) { settings, value ->
            settings.copy(warmth = value)
        }
    }

    private fun addAdjust(
        label: String,
        from: Float,
        to: Float,
        formatter: (Float) -> String,
        getter: (EditRecipe) -> Float,
        setter: (AdjustmentSettings, Float) -> AdjustmentSettings
    ) {
        val initial = getter(viewModel.state.value.recipe)
        val row = addSlider(
            container = binding.adjustContainer,
            label = label,
            from = from,
            to = to,
            initial = initial,
            formatter = formatter,
            getter = getter
        ) { value ->
            viewModel.setAdjustments { settings -> setter(settings, value) }
        }
        adjustBindings.add(row)
    }

    private fun addBeautify(
        label: String,
        getter: (EditRecipe) -> Float,
        setter: (BeautifySettings, Float) -> BeautifySettings
    ) {
        val row = addSlider(
            container = binding.beautifyContainer,
            label = label,
            from = 0f,
            to = 100f,
            initial = getter(viewModel.state.value.recipe),
            formatter = ::formatPercent,
            getter = getter
        ) { value ->
            viewModel.setBeautify { settings -> setter(settings, value) }
        }
        beautifyBindings.add(row)
    }

    private fun addSlider(
        container: LinearLayout,
        label: String,
        from: Float,
        to: Float,
        initial: Float,
        formatter: (Float) -> String,
        getter: (EditRecipe) -> Float,
        onChange: (Float) -> Unit
    ): SliderBinding {
        val row = LinearLayout(this).apply {
            orientation = LinearLayout.HORIZONTAL
            gravity = Gravity.CENTER_VERTICAL
        }
        val labelView = TextView(this).apply {
            text = label
            textSize = 12f
            setTextColor(getColor(R.color.text_secondary))
            layoutParams = LinearLayout.LayoutParams(dp(84), LinearLayout.LayoutParams.WRAP_CONTENT)
        }
        val safeInitial = initial.coerceIn(from, to)
        val slider = Slider(this).apply {
            valueFrom = from
            valueTo = to
            // 连续滑杆：自动调色/配方写入的任意浮点值都可安全回填。
            stepSize = 0f
            value = safeInitial
            minimumHeight = dp(40)
            layoutParams = LinearLayout.LayoutParams(0, LinearLayout.LayoutParams.WRAP_CONTENT, 1f)
        }
        val valueView = TextView(this).apply {
            text = formatter(safeInitial)
            textSize = 11f
            gravity = Gravity.END
            setTextColor(getColor(R.color.text_primary))
            layoutParams = LinearLayout.LayoutParams(dp(58), LinearLayout.LayoutParams.WRAP_CONTENT)
        }
        slider.addOnChangeListener { _, value, fromUser ->
            valueView.text = formatter(value)
            if (fromUser) onChange(value)
        }
        row.addView(labelView)
        row.addView(slider)
        row.addView(valueView)
        container.addView(row)
        return SliderBinding(slider, valueView, formatter, getter)
    }

    private fun setupLogPanel() {
        val mapping = mapOf(
            binding.chipLogNone.id to LogProfile.NONE,
            binding.chipSlog3.id to LogProfile.S_LOG3,
            binding.chipVlog.id to LogProfile.V_LOG,
            binding.chipLogc.id to LogProfile.LOGC,
            binding.chipHlg.id to LogProfile.HLG
        )
        for ((chipId, profile) in mapping) {
            val chip = binding.logChips.findViewById<Chip>(chipId) ?: continue
            chip.setOnCheckedChangeListener { _, checked ->
                if (checked && !suppressLogChipCallback) {
                    viewModel.setLogProfile(profile)
                }
            }
        }
        binding.logStrengthSlider.addOnChangeListener { _, value, fromUser ->
            binding.logStrengthLabel.text =
                getString(R.string.editor_log_strength, Formatters.percent(value))
            if (fromUser) viewModel.setLogStrength(value)
        }
        binding.logStrengthLabel.text = getString(
            R.string.editor_log_strength,
            Formatters.percent(binding.logStrengthSlider.value)
        )
    }

    private fun setupCurvePanel() {
        binding.curveView.setCurveChannel(currentCurveChannel)
        binding.curveView.onCurveChanged = { points ->
            viewModel.updateCurve(currentCurveChannel, points)
        }
        val mapping = mapOf(
            binding.chipCurveLuma.id to CurveChannel.LUMA,
            binding.chipCurveRgb.id to CurveChannel.RGB,
            binding.chipCurveRed.id to CurveChannel.RED,
            binding.chipCurveGreen.id to CurveChannel.GREEN,
            binding.chipCurveBlue.id to CurveChannel.BLUE
        )
        for ((chipId, channel) in mapping) {
            val chip = binding.curveChips.findViewById<Chip>(chipId) ?: continue
            chip.setOnCheckedChangeListener { _, checked ->
                if (checked && !suppressCurveChipCallback) {
                    currentCurveChannel = channel
                    binding.curveView.setCurveChannel(channel)
                    binding.curveView.setPoints(
                        viewModel.state.value.recipe.curves.pointsFor(channel)
                    )
                }
            }
        }
        binding.curveResetButton.setOnClickListener {
            viewModel.resetCurve(currentCurveChannel)
            binding.curveView.setPoints(CurveSet.IDENTITY_POINTS)
        }
    }

    private fun observe() {
        lifecycleScope.launch {
            repeatOnLifecycle(Lifecycle.State.STARTED) {
                launch {
                    viewModel.state.collect { state -> render(state) }
                }
                launch {
                    viewModel.events.collect { event -> handleEvent(event) }
                }
            }
        }
    }

    // ---------------------------------------------------------------------
    // 渲染
    // ---------------------------------------------------------------------

    private fun render(state: EditorUiState) {
        val bitmap = state.previewBitmap
        if (bitmap != null && bitmap !== lastPreviewBitmap) {
            lastPreviewBitmap = bitmap
            binding.previewImage.setImageBitmap(bitmap)
        }
        val busy = state.loading || state.rendering
        binding.previewProgress.isVisible = busy
        binding.previewHint.isVisible = state.rendering && !state.loading
        binding.previewHint.setText(R.string.editor_preview_rendering)
        binding.toolbar.menu.findItem(R.id.action_save)?.isEnabled =
            !state.loading && !state.saving && state.previewBitmap != null
        binding.toolbar.menu.findItem(R.id.action_auto)?.isEnabled =
            !state.loading && state.previewBitmap != null && !state.autoGradeLoading

        if (state.controlsRevision != lastRevision) {
            lastRevision = state.controlsRevision
            syncControls(state.recipe)
        }

        syncStrengthSliders(state)
        renderLutList(state)
        renderSaveDialog(state)

        val error = state.loadError
        if (error != null && error != lastError) {
            lastError = error
            snackbar(error)
        } else if (error == null) {
            lastError = null
        }
    }

    private fun syncControls(recipe: EditRecipe) {
        for (binding in adjustBindings) {
            syncSlider(binding, binding.getValue(recipe))
        }
        for (binding in beautifyBindings) {
            syncSlider(binding, binding.getValue(recipe))
        }
        val lutStrength = recipe.lutStrength.coerceIn(0f, 1f)
        if (abs(binding.lutStrengthSlider.value - lutStrength) > 0.005f) {
            binding.lutStrengthSlider.value = lutStrength
        }
        binding.lutStrengthLabel.text =
            getString(R.string.editor_strength, Formatters.percent(lutStrength))

        val logStrength = recipe.logStrength.coerceIn(0f, 1f)
        if (abs(binding.logStrengthSlider.value - logStrength) > 0.005f) {
            binding.logStrengthSlider.value = logStrength
        }
        binding.logStrengthLabel.text =
            getString(R.string.editor_log_strength, Formatters.percent(logStrength))
        val targetChip = when (recipe.logProfile) {
            LogProfile.NONE -> R.id.chipLogNone
            LogProfile.S_LOG3 -> R.id.chipSlog3
            LogProfile.V_LOG -> R.id.chipVlog
            LogProfile.LOGC -> R.id.chipLogc
            LogProfile.HLG -> R.id.chipHlg
        }
        if (binding.logChips.checkedChipId != targetChip) {
            suppressLogChipCallback = true
            binding.logChips.check(targetChip)
            suppressLogChipCallback = false
        }
        binding.curveView.setPoints(recipe.curves.pointsFor(currentCurveChannel))
    }

    private fun syncStrengthSliders(state: EditorUiState) {
        val lutStrength = state.recipe.lutStrength.coerceIn(0f, 1f)
        if (abs(binding.lutStrengthSlider.value - lutStrength) > 0.005f) {
            binding.lutStrengthSlider.value = lutStrength
        }
        binding.lutStrengthLabel.text =
            getString(R.string.editor_strength, Formatters.percent(lutStrength))
        val logStrength = state.recipe.logStrength.coerceIn(0f, 1f)
        if (abs(binding.logStrengthSlider.value - logStrength) > 0.005f) {
            binding.logStrengthSlider.value = logStrength
        }
        binding.logStrengthLabel.text =
            getString(R.string.editor_log_strength, Formatters.percent(logStrength))
    }

    private fun syncSlider(sliderBinding: SliderBinding, value: Float) {
        val clamped = value.coerceIn(
            sliderBinding.slider.valueFrom,
            sliderBinding.slider.valueTo
        )
        if (abs(sliderBinding.slider.value - clamped) > 0.0005f) {
            sliderBinding.slider.value = clamped
        }
        sliderBinding.valueText.text = sliderBinding.formatter(clamped)
    }

    private fun renderLutList(state: EditorUiState, force: Boolean = false) {
        val signature = "${state.lutItems.size}|${state.lutThumbnails.size}|" +
            "${state.recipe.lutId}|$currentCategory"
        if (!force && signature == lastLutSignature) return
        lastLutSignature = signature

        val selected = state.recipe.lutId
        val displays = state.lutItems
            .filter { item ->
                when (currentCategory) {
                    "全部" -> true
                    "最近" -> recentLutIds.contains(item.id)
                    "收藏" -> favoriteLutIds.contains(item.id)
                    "我的" -> item.isUser
                    else -> item.categoryLabel == currentCategory
                }
            }
            .map { item ->
                LutDisplayItem(
                    entry = item,
                    thumbnail = state.lutThumbnails[item.id],
                    selected = item.id == selected
                )
            }
        lutAdapter.submitList(displays)
    }

    private fun renderSaveDialog(state: EditorUiState) {
        if (state.saving) {
            ensureSaveDialog()
            saveDialogBinding?.progressMessage?.text =
                state.saveMessage.ifBlank { getString(R.string.editor_saving) }
        } else if (saveDialog != null) {
            dismissSaveDialog()
        }
    }

    // ---------------------------------------------------------------------
    // 事件与对话框
    // ---------------------------------------------------------------------

    private fun handleEvent(event: EditorEvent) {
        when (event) {
            is EditorEvent.Saved -> {
                dismissSaveDialog()
                snackbar(getString(R.string.editor_saved))
                if (event.sampled) {
                    toast("原图过大，已按内存上限缩放后导出")
                }
            }
            is EditorEvent.Error -> {
                dismissSaveDialog()
                snackbar(event.message)
            }
            is EditorEvent.Message -> snackbar(event.message)
            is EditorEvent.Suggestions -> showSuggestions(event.suggestions)
        }
    }

    private fun showSuggestions(suggestions: List<AutoGradeSuggestion>) {
        if (suggestions.isEmpty()) return
        val container = LinearLayout(this).apply {
            orientation = LinearLayout.VERTICAL
            setPadding(dp(20), dp(8), dp(20), 0)
        }
        // 明确产品边界：端侧启发式分析，不宣称大模型。
        container.addView(TextView(this).apply {
            text = "端侧启发式分析（不上传原图），建议仅供参考"
            textSize = 11f
            setTextColor(getColor(R.color.text_disabled))
            setPadding(0, 0, 0, dp(8))
        })
        var dialog: AlertDialog? = null
        for (suggestion in suggestions) {
            val button = MaterialButton(
                this,
                null,
                com.google.android.material.R.attr.materialButtonOutlinedStyle
            ).apply {
                isAllCaps = false
                gravity = Gravity.START or Gravity.CENTER_VERTICAL
                textSize = 12f
                setTextColor(getColor(R.color.text_primary))
                text = "${suggestion.name} · ${Formatters.percent(suggestion.confidence)}%\n" +
                    suggestion.reason
                setPadding(dp(12), dp(8), dp(12), dp(8))
                layoutParams = LinearLayout.LayoutParams(
                    LinearLayout.LayoutParams.MATCH_PARENT,
                    LinearLayout.LayoutParams.WRAP_CONTENT
                ).apply { bottomMargin = dp(6) }
                setOnClickListener {
                    viewModel.applySuggestion(suggestion)
                    dialog?.dismiss()
                }
            }
            container.addView(button)
        }
        dialog = MaterialAlertDialogBuilder(this)
            .setTitle(R.string.editor_auto_grade)
            .setView(container)
            .setNegativeButton(R.string.action_cancel, null)
            .create()
        dialog.show()
    }

    private fun showRecipeMenu() {
        val options = arrayOf<CharSequence>(
            getString(R.string.editor_recipe_save),
            getString(R.string.editor_recipe_load)
        )
        MaterialAlertDialogBuilder(this)
            .setTitle(R.string.editor_recipe)
            .setItems(options) { _, which ->
                if (which == 0) promptSaveRecipe() else promptLoadRecipe()
            }
            .setNegativeButton(R.string.action_cancel, null)
            .show()
    }

    private fun promptSaveRecipe() {
        val input = EditText(this).apply {
            hint = getString(R.string.editor_recipe_name_hint)
            setSingleLine(true)
        }
        val wrapper = FrameLayout(this).apply {
            setPadding(dp(20), dp(8), dp(20), 0)
            addView(
                input,
                FrameLayout.LayoutParams(
                    FrameLayout.LayoutParams.MATCH_PARENT,
                    FrameLayout.LayoutParams.WRAP_CONTENT
                )
            )
        }
        MaterialAlertDialogBuilder(this)
            .setTitle(R.string.editor_recipe_save)
            .setView(wrapper)
            .setPositiveButton(R.string.action_save) { _, _ ->
                val name = input.text?.toString().orEmpty()
                if (name.isBlank()) {
                    toast("请输入配方名称")
                } else if (recipeStore.save(name, viewModel.state.value.recipe)) {
                    toast(getString(R.string.editor_recipe_saved))
                } else {
                    toast("保存配方失败")
                }
            }
            .setNegativeButton(R.string.action_cancel, null)
            .show()
    }

    private fun promptLoadRecipe() {
        val entries = recipeStore.list()
        if (entries.isEmpty()) {
            toast(getString(R.string.editor_recipe_empty))
            return
        }
        val names = entries.map { it.name }.toTypedArray()
        MaterialAlertDialogBuilder(this)
            .setTitle(R.string.editor_recipe_load)
            .setItems(names) { _, which ->
                val recipe = recipeStore.load(entries[which])
                if (recipe == null) {
                    toast(getString(R.string.editor_recipe_invalid))
                } else {
                    viewModel.applyRecipe(recipe)
                    toast(getString(R.string.editor_recipe_loaded))
                }
            }
            .setNegativeButton(R.string.action_cancel, null)
            .show()
    }

    private fun ensureSaveDialog() {
        if (saveDialog != null) return
        val dialogBinding = DialogProgressBinding.inflate(layoutInflater)
        val dialog = MaterialAlertDialogBuilder(this)
            .setTitle(R.string.editor_saving)
            .setView(dialogBinding.root)
            .setCancelable(false)
            .create()
        dialogBinding.progressCancel.setOnClickListener {
            viewModel.cancelSave()
        }
        dialog.setOnDismissListener {
            saveDialog = null
            saveDialogBinding = null
        }
        dialog.show()
        saveDialog = dialog
        saveDialogBinding = dialogBinding
    }

    private fun dismissSaveDialog() {
        val dialog = saveDialog ?: return
        saveDialog = null
        saveDialogBinding = null
        try {
            dialog.dismiss()
        } catch (e: Exception) {
            // 活动销毁阶段忽略。
        }
    }

    // ---------------------------------------------------------------------
    // 辅助
    // ---------------------------------------------------------------------

    private fun loadLutPreferences() {
        try {
            val raw = lutPrefs.getString(KEY_RECENT_LUTS, "") ?: ""
            recentLutIds = raw.split(',')
                .map { it.trim() }
                .filter { it.isNotEmpty() }
                .distinct()
                .take(MAX_RECENT_LUTS)
            favoriteLutIds = lutPrefs.getStringSet(KEY_FAVORITE_LUTS, emptySet())
                ?.toSet()
                ?: emptySet()
        } catch (e: Exception) {
            recentLutIds = emptyList()
            favoriteLutIds = emptySet()
        }
    }

    private fun recordRecentLut(id: String) {
        if (id.isBlank()) return
        val updated = (listOf(id) + recentLutIds.filter { it != id }).take(MAX_RECENT_LUTS)
        recentLutIds = updated
        try {
            lutPrefs.edit().putString(KEY_RECENT_LUTS, updated.joinToString(",")).apply()
        } catch (e: Exception) {
            // 偏好写入失败不影响本次使用。
        }
        if (currentCategory == "最近") {
            renderLutList(viewModel.state.value, force = true)
        }
    }

    private fun toggleFavoriteLut(entry: EditorLutItem) {
        val next = favoriteLutIds.toMutableSet()
        val added = next.add(entry.id)
        if (!added) next.remove(entry.id)
        favoriteLutIds = next
        try {
            lutPrefs.edit().putStringSet(KEY_FAVORITE_LUTS, next).apply()
        } catch (e: Exception) {
            // 忽略偏好写入失败。
        }
        toast(if (added) "已收藏「${entry.name}」" else "已取消收藏「${entry.name}」")
        if (currentCategory == "收藏") {
            renderLutList(viewModel.state.value, force = true)
        }
    }

    private fun formatEv(value: Float): String = String.format(Locale.US, "%+.1f", value)

    private fun formatSigned(value: Float): String {
        val rounded = value.roundToInt()
        return when {
            rounded > 0 -> "+$rounded"
            rounded < 0 -> rounded.toString()
            else -> "0"
        }
    }

    private fun formatPercent(value: Float): String = "${value.roundToInt()}%"

    private fun dp(value: Int): Int = (value * resources.displayMetrics.density).toInt()

    private fun snackbar(message: String) {
        Snackbar.make(binding.root, message, Snackbar.LENGTH_LONG).show()
    }

    private fun toast(message: String) {
        Toast.makeText(this, message, Toast.LENGTH_SHORT).show()
    }

    private data class SliderBinding(
        val slider: Slider,
        val valueText: TextView,
        val formatter: (Float) -> String,
        val getValue: (EditRecipe) -> Float
    )

    companion object {
        private const val EXTRA_URI = "com.lumacraft.gallery.extra.EDITOR_URI"
        private const val EXTRA_PRESET_ID = "com.lumacraft.gallery.extra.EDITOR_PRESET"
        private const val EXTRA_STRENGTH = "com.lumacraft.gallery.extra.EDITOR_STRENGTH"
        private const val LUT_PREFS_NAME = "editor_lut_prefs"
        private const val KEY_RECENT_LUTS = "recent_luts"
        private const val KEY_FAVORITE_LUTS = "favorite_luts"
        private const val MAX_RECENT_LUTS = 8

        fun buildIntent(
            context: Context,
            uri: String,
            presetId: String? = null,
            strength: Float = 1f
        ): Intent = Intent(context, EditorActivity::class.java).apply {
            putExtra(EXTRA_URI, uri)
            if (!presetId.isNullOrBlank()) putExtra(EXTRA_PRESET_ID, presetId)
            putExtra(EXTRA_STRENGTH, strength)
        }
    }
}
