package com.lumacraft.gallery.editor

import android.content.Context
import android.util.Log
import java.io.File
import java.util.Locale

/** 已保存配方条目。 */
data class RecipeEntry(val name: String, val file: File)

/**
 * 配方文件仓库：filesDir 下 recipes 目录中的 JSON 文件。
 *
 * 注意：注释里不要出现形如 "斜杠星号" 的连续字符——Kotlin 支持嵌套块注释，
 * 会把它当成新的注释开始。
 *
 * - 文件名清洗（中文/字母/数字保留），防路径穿越；
 * - 写入使用临时文件 + 重命名，异常回滚；
 * - 读取限制 64KB，解析失败返回 null。
 */
class RecipeStore(context: Context) {

    private val directory = File(context.filesDir, DIR_NAME)

    fun list(): List<RecipeEntry> {
        return try {
            val files = directory.listFiles { file ->
                file.isFile && file.name.endsWith(".json", ignoreCase = true)
            } ?: return emptyList()
            files.sortedByDescending { it.lastModified() }
                .take(MAX_RECIPES)
                .map { file -> RecipeEntry(file.nameWithoutExtension, file) }
        } catch (e: Exception) {
            Log.w(TAG, "列出配方失败", e)
            emptyList()
        }
    }

    fun save(name: String, recipe: EditRecipe): Boolean {
        val safeName = sanitizeName(name) ?: return false
        return try {
            if (!directory.exists() && !directory.mkdirs()) return false
            val target = File(directory, "$safeName.json")
            val json = recipe.sanitized().toJsonString()
            if (json.length > EditRecipe.MAX_CHARS) return false
            val temp = File(directory, "$safeName.${System.nanoTime()}.tmp")
            try {
                temp.writeText(json, Charsets.UTF_8)
                if (!temp.renameTo(target)) {
                    target.delete()
                    if (!temp.renameTo(target)) {
                        temp.delete()
                        return false
                    }
                }
            } catch (e: Exception) {
                temp.delete()
                throw e
            }
            true
        } catch (e: Exception) {
            Log.w(TAG, "保存配方失败", e)
            false
        }
    }

    fun load(entry: RecipeEntry): EditRecipe? {
        return try {
            if (!entry.file.isFile || entry.file.length() > EditRecipe.MAX_CHARS) return null
            EditRecipe.fromJsonString(entry.file.readText(Charsets.UTF_8))
        } catch (e: Exception) {
            Log.w(TAG, "读取配方失败", e)
            null
        }
    }

    fun delete(entry: RecipeEntry): Boolean {
        return try {
            !entry.file.exists() || entry.file.delete()
        } catch (e: Exception) {
            Log.w(TAG, "删除配方失败", e)
            false
        }
    }

    private fun sanitizeName(raw: String): String? {
        val cleaned = raw.trim()
            .replace(Regex("[\\\\/:*?\"<>|\\s]+"), "_")
            .trim('_', '.', ' ')
            .take(40)
        return if (cleaned.isBlank()) null else cleaned
    }

    companion object {
        private const val TAG = "RecipeStore"
        private const val DIR_NAME = "recipes"
        private const val MAX_RECIPES = 100
    }
}
