package com.lumacraft.gallery.sync

import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.SupervisorJob

/**
 * 进程级 P2P 会话持有者：连接、处理任务与状态放在 Application 作用域，
 * SyncActivity 切页/重建/退到后台时不再关闭连接或取消任务。
 *
 * 由前台服务 [P2pKeepAliveService] 在后台保持进程存活；
 * 只有用户显式取消配对/断开时才关闭客户端。
 */
object P2pSessionHolder {

    @Volatile
    var client: SecureP2pClient? = null

    @Volatile
    var connecting: Boolean = false

    @Volatile
    var processing: Boolean = false

    @Volatile
    var statusText: String? = null

    @Volatile
    var progressPercent: Int = -1

    @Volatile
    var progressText: String? = null

    @Volatile
    var resultText: String? = null

    @Volatile
    var workflows: List<WorkflowInfo> = emptyList()

    @Volatile
    var selectedWorkflow: WorkflowInfo? = null

    var job: Job? = null

    /** 与 Activity 生命周期无关的处理作用域（Main 调度，UI 调用保持原语义）。 */
    val scope: CoroutineScope = CoroutineScope(SupervisorJob() + Dispatchers.Main.immediate)

    fun hasSession(): Boolean = client?.connected == true

    fun reset() {
        job?.cancel()
        job = null
        try {
            client?.close()
        } catch (e: Exception) {
            // 忽略
        }
        client = null
        connecting = false
        processing = false
        statusText = null
        progressPercent = -1
        progressText = null
        resultText = null
        workflows = emptyList()
        selectedWorkflow = null
    }
}
