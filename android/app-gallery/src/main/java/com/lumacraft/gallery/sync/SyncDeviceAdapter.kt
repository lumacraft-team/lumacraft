package com.lumacraft.gallery.sync

import android.view.LayoutInflater
import android.view.ViewGroup
import androidx.core.content.ContextCompat
import androidx.core.view.isVisible
import androidx.recyclerview.widget.RecyclerView
import com.lumacraft.gallery.R
import com.lumacraft.gallery.databinding.ItemSyncDeviceBinding

/**
 * 扫描结果列表：点击选择一台电脑，选中项用青色描边与勾选图标标记。
 */
class SyncDeviceAdapter(
    private val onSelect: (SyncEndpoint) -> Unit
) : RecyclerView.Adapter<SyncDeviceAdapter.DeviceHolder>() {

    private var items: List<SyncEndpoint> = emptyList()
    private var selectedIp: String? = null

    fun submit(newItems: List<SyncEndpoint>, newSelectedIp: String?) {
        items = newItems
        selectedIp = newSelectedIp
        @Suppress("NotifyDataSetChanged")
        notifyDataSetChanged()
    }

    fun selectedEndpoint(): SyncEndpoint? =
        selectedIp?.let { ip -> items.firstOrNull { it.ip == ip } }

    override fun getItemCount(): Int = items.size

    override fun onCreateViewHolder(parent: ViewGroup, viewType: Int): DeviceHolder {
        val binding = ItemSyncDeviceBinding.inflate(
            LayoutInflater.from(parent.context),
            parent,
            false
        )
        return DeviceHolder(binding)
    }

    override fun onBindViewHolder(holder: DeviceHolder, position: Int) {
        val endpoint = items[position]
        holder.bind(endpoint, endpoint.ip == selectedIp)
    }

    inner class DeviceHolder(
        private val binding: ItemSyncDeviceBinding
    ) : RecyclerView.ViewHolder(binding.root) {

        fun bind(endpoint: SyncEndpoint, selected: Boolean) {
            val context = binding.root.context
            binding.deviceName.text = endpoint.displayName
            binding.deviceAddress.text = endpoint.address
            binding.deviceBluetooth.isVisible = endpoint.viaBluetooth
            binding.deviceSelected.isVisible = selected
            binding.deviceCard.setStrokeColor(
                ContextCompat.getColor(
                    context,
                    if (selected) R.color.accent_teal else R.color.outline
                )
            )
            binding.deviceCard.setCardBackgroundColor(
                ContextCompat.getColor(
                    context,
                    if (selected) R.color.surface_variant else R.color.surface
                )
            )
            binding.deviceCard.setOnClickListener { onSelect(endpoint) }
            binding.deviceCard.contentDescription = if (selected) {
                "${endpoint.displayName}，${endpoint.address}，已选中"
            } else {
                "${endpoint.displayName}，${endpoint.address}"
            }
        }
    }
}
