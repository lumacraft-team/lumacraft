package com.lumacraft.gallery.batch

import android.app.Application
import androidx.lifecycle.AndroidViewModel
import androidx.lifecycle.viewModelScope
import com.lumacraft.shared.media.MediaStoreRepository
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.Job
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.update
import kotlinx.coroutines.launch

data class BatchUiState(
    val uris: List<String> = emptyList(),
    val running: Boolean = false,
    val processed: Int = 0,
    val total: Int = 0,
    val currentName: String = "",
    val result: BatchProcessor.Result? = null,
    val cancelled: Boolean = false,
    val error: String? = null
)

/**
 * 批量导出 ViewModel：任务在 ViewModel 作用域执行，旋转屏幕不会中断；
 * 用户取消时协程取消，已完成文件保留在 Pictures/LumaCraft/Batch。
 */
class BatchViewModel(application: Application) : AndroidViewModel(application) {

    private val repository = MediaStoreRepository(application)
    private val _state = MutableStateFlow(BatchUiState())
    val state: StateFlow<BatchUiState> = _state.asStateFlow()

    private var job: Job? = null

    fun initUris(uris: List<String>) {
        if (_state.value.uris.isNotEmpty()) return
        _state.update { it.copy(uris = uris.distinct()) }
    }

    fun start(options: BatchOptions) {
        val current = _state.value
        if (current.running) return
        val uris = current.uris
        if (uris.isEmpty()) return
        job?.cancel()
        _state.update {
            it.copy(
                running = true,
                processed = 0,
                total = uris.size,
                currentName = "",
                result = null,
                cancelled = false,
                error = null
            )
        }
        job = viewModelScope.launch {
            try {
                val result = BatchProcessor.process(
                    context = getApplication<Application>(),
                    repository = repository,
                    uris = uris,
                    options = options
                ) { progress ->
                    _state.update {
                        it.copy(
                            processed = progress.index,
                            total = progress.total,
                            currentName = progress.displayName
                        )
                    }
                }
                _state.update { it.copy(running = false, result = result) }
            } catch (e: CancellationException) {
                _state.update { it.copy(running = false, cancelled = true) }
                throw e
            } catch (e: Exception) {
                _state.update {
                    it.copy(running = false, error = e.message ?: "批量导出失败")
                }
            }
        }
    }

    fun cancel() {
        job?.cancel()
    }

    override fun onCleared() {
        job?.cancel()
        super.onCleared()
    }
}
