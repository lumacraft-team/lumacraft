package com.lumacraft.gallery

import androidx.fragment.app.Fragment
import androidx.fragment.app.FragmentActivity
import androidx.viewpager2.adapter.FragmentStateAdapter
import com.lumacraft.gallery.albums.AlbumsFragment
import com.lumacraft.gallery.organize.OrganizerFragment
import com.lumacraft.gallery.photos.PhotosFragment

/** 主界面三页：照片 / 相册 / 整理。ViewPager2 自管理 Fragment 生命周期与状态。 */
class GalleryPagerAdapter(activity: FragmentActivity) : FragmentStateAdapter(activity) {

    override fun getItemCount(): Int = PAGE_COUNT

    override fun createFragment(position: Int): Fragment = when (position) {
        0 -> PhotosFragment()
        1 -> AlbumsFragment()
        else -> OrganizerFragment()
    }

    companion object {
        const val PAGE_COUNT = 3
    }
}
