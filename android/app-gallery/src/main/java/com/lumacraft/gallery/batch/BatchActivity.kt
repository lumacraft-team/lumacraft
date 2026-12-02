package com.lumacraft.gallery.batch

import android.content.Context
import android.content.Intent
import android.net.Uri
import android.os.Bundle
import android.view.View
import android.widget.ArrayAdapter
import android.widget.Toast
import androidx.activity.viewModels
import androidx.appcompat.app.AppCompatActivity
import androidx.core.view.isVisible
import androidx.lifecycle.Lifecycle
import androidx.lifecycle.lifecycleScope
import androidx.lifecycle.repeatOnLifecycle
import com.google.android.material.dialog.MaterialAlertDialogBuilder
import com.google.android.material.snackbar.Snackbar
import com.lumacraft.gallery.R
import com.lumacraft.gallery.databinding.ActivityBatchBinding
import com.lumacraft.gallery.editor.EditorLuts
import com.lumacraft.gallery.util.Formatters
import kotlinx.coroutines.launch
import kotlin.math.roundToInt

/**
 * 批量导出页面：滤镜/强度/长边/格式/质量/自动调色，进度与取消，失败汇总。
 * 输出到 Pictures/LumaCraft/Batch，不修改任何原图。
 */
class BatchActivity : AppCompatActivity() {

    private lateinit var binding: ActivityBatchBinding
    private val viewModel: BatchViewModel by viewModels()

    private var currentFormat = BatchFormat.JPEG
    private var lastResultShown: BatchProcessor.Result? = null
    private var lastError: String? = null
    private var cancelledShown = false

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        binding = ActivityBatchBinding.inflate(layoutInflater)
        setContentView(binding.root)

        val uris = intent.getStringArrayListExtra(EXTRA_URIS)?.filter { it.isNotBlank() }
            ?: emptyList()
        if (uris.isEmpty()) {
            toast(getString(R.string.batch_none_selected))
            finish()
            return
        }
        viewModel.initUris(uris)

        binding.toolbar.setNavigationOnClickListener { finish() }
        binding.batchCount.text = getString(R.string.batch_count, uris.size)
        setupOptions()
        setupButtons()
        observe()
    }

    private fun setupOptions() {
        val lutNames = ArrayList<String>(EditorLuts.all.size + 1)
        lutNames.add("原图（不套滤镜）")
        lutNames.addAll(EditorLuts.all.map { it.name })
        binding.lutSpinner.adapter = ArrayAdapter(
            this,
            android.R.layout.simple_spinner_item,
            lutNames
        ).apply { setDropDownViewResource(android.R.layout.simple_spinner_dropdown_item) }

        val edgeNames = listOf(
            getString(R.string.batch_long_edge_original),
            getString(R.string.batch_long_edge_2048),
            getString(R.string.batch_long_edge_4096)
        )
        binding.longEdgeSpinner.adapter = ArrayAdapter(
            this,
            android.R.layout.simple_spinner_item,
            edgeNames
        ).apply { setDropDownViewResource(android.R.layout.simple_spinner_dropdown_item) }

        updateStrengthLabel(binding.strengthSlider.value)
        binding.strengthSlider.addOnChangeListener { _, value, _ ->
            updateStrengthLabel(value)
        }
        updateQualityLabel(binding.qualitySlider.value.roundToInt())
        binding.qualitySlider.addOnChangeListener { _, value, _ ->
            updateQualityLabel(value.roundToInt())
        }

        binding.formatChips.setOnCheckedStateChangeListener { _, checkedIds ->
            currentFormat = when (checkedIds.firstOrNull()) {
                R.id.chipPng -> BatchFormat.PNG
                R.id.chipWebp -> BatchFormat.WEBP
                else -> BatchFormat.JPEG
            }
            binding.qualitySlider.isEnabled = currentFormat != BatchFormat.PNG
            binding.qualityLabel.alpha = if (currentFormat == BatchFormat.PNG) 0.4f else 1f
        }
    }

    private fun setupButtons() {
        binding.startButton.setOnClickListener {
            if (viewModel.state.value.running) return@setOnClickListener
            cancelledShown = false
            viewModel.start(buildOptions())
        }
        binding.cancelButton.setOnClickListener {
            viewModel.cancel()
        }
    }

    private fun buildOptions(): BatchOptions {
        val lutIndex = binding.lutSpinner.selectedItemPosition
        val lutId = if (lutIndex <= 0) {
            null
        } else {
            EditorLuts.all.getOrNull(lutIndex - 1)?.id
        }
        val longEdge = when (binding.longEdgeSpinner.selectedItemPosition) {
            1 -> 2048
            2 -> 4096
            else -> 0
        }
        return BatchOptions(
            lutId = lutId,
            lutStrength = binding.strengthSlider.value,
            longEdge = longEdge,
            format = currentFormat,
            quality = binding.qualitySlider.value.roundToInt(),
            autoGrade = binding.autoGradeSwitch.isChecked
        )
    }

    private fun observe() {
        lifecycleScope.launch {
            repeatOnLifecycle(Lifecycle.State.STARTED) {
                viewModel.state.collect { state -> render(state) }
            }
        }
    }

    private fun render(state: BatchUiState) {
        binding.startButton.isEnabled = !state.running && state.uris.isNotEmpty()
        binding.progressBar.isVisible = state.running
        binding.progressText.isVisible = state.running
        binding.cancelButton.isVisible = state.running

        if (state.running) {
            val total = state.total.coerceAtLeast(0)
            if (total > 0) {
                binding.progressBar.isIndeterminate = false
                binding.progressBar.max = total
                binding.progressBar.setProgressCompat(state.processed.coerceIn(0, total), true)
                val name = state.currentName.take(28)
                binding.progressText.text = getString(
                    R.string.batch_progress,
                    state.processed,
                    total
                ) + if (name.isNotBlank()) " · $name" else ""
            } else {
                binding.progressBar.isIndeterminate = true
                binding.progressText.setText(R.string.batch_start)
            }
        }

        val result = state.result
        if (result != null && result !== lastResultShown) {
            lastResultShown = result
            showResult(result)
        }

        if (state.cancelled && !cancelledShown) {
            cancelledShown = true
            snackbar(getString(R.string.batch_cancelled))
        }
        val error = state.error
        if (error != null && error != lastError) {
            lastError = error
            snackbar(error)
        } else if (error == null) {
            lastError = null
        }
    }

    private fun showResult(result: BatchProcessor.Result) {
        if (isFinishing || isDestroyed) return
        val builder = StringBuilder()
        builder.append(getString(R.string.batch_done, result.success, result.failures.size))
        builder.append("\n\n输出目录：Pictures/LumaCraft/Batch")
        if (result.failures.isNotEmpty()) {
            builder.append("\n\n").append(getString(R.string.batch_failures)).append("：")
            result.failures.take(10).forEach { failure ->
                builder.append("\n· ").append(displayName(failure.uri)).append("：")
                    .append(failure.message)
            }
            if (result.failures.size > 10) {
                builder.append("\n… 另有 ").append(result.failures.size - 10).append(" 项")
            }
        }
        MaterialAlertDialogBuilder(this)
            .setTitle(R.string.batch_title)
            .setMessage(builder.toString())
            .setPositiveButton(R.string.action_confirm) { _, _ ->
                if (!isFinishing) finish()
            }
            .setNegativeButton(R.string.action_close, null)
            .show()
    }

    private fun displayName(uriString: String): String {
        return try {
            Uri.parse(uriString).lastPathSegment ?: uriString
        } catch (e: Exception) {
            uriString
        }
    }

    private fun updateStrengthLabel(value: Float) {
        binding.strengthLabel.text =
            getString(R.string.batch_option_strength) + "：${Formatters.percent(value)}%"
    }

    private fun updateQualityLabel(value: Int) {
        binding.qualityLabel.text = getString(R.string.batch_option_quality) + "：$value"
    }

    private fun snackbar(message: String) {
        Snackbar.make(binding.root, message, Snackbar.LENGTH_LONG).show()
    }

    private fun toast(message: String) {
        Toast.makeText(this, message, Toast.LENGTH_SHORT).show()
    }

    companion object {
        private const val EXTRA_URIS = "com.lumacraft.gallery.extra.BATCH_URIS"

        fun buildIntent(context: Context, uris: List<String>): Intent =
            Intent(context, BatchActivity::class.java).apply {
                putStringArrayListExtra(EXTRA_URIS, ArrayList(uris))
            }
    }
}
