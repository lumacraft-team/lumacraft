-- LumaCraft 云后端数据库结构（MySQL 5.7 / 8.0 兼容）
-- 幂等：全部使用 CREATE TABLE IF NOT EXISTS，可安全重复执行（启动迁移与 DAS 手动执行均适用）。
-- 字符集统一 utf8mb4，避免中文/emoji 截断；时间使用 DATETIME(3) 便于毫秒级排序。
--
-- 说明：迁移器按分号切分语句，本文件不要加入存储过程/触发器等多分号语句。

-- 用户表：当前版本未开放注册登录，保留表结构供后续接入 IAM/自有账号体系。
CREATE TABLE IF NOT EXISTS users (
  id BIGINT UNSIGNED NOT NULL AUTO_INCREMENT,
  username VARCHAR(64) NOT NULL COMMENT '登录名/唯一标识',
  display_name VARCHAR(128) NULL COMMENT '展示名',
  created_at DATETIME(3) NOT NULL DEFAULT CURRENT_TIMESTAMP(3),
  updated_at DATETIME(3) NOT NULL DEFAULT CURRENT_TIMESTAMP(3) ON UPDATE CURRENT_TIMESTAMP(3),
  PRIMARY KEY (id),
  UNIQUE KEY uk_users_username (username)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci COMMENT='LumaCraft 用户';

-- 项目表：桌面端工作流/移动端创作的同步单元。
CREATE TABLE IF NOT EXISTS projects (
  id BIGINT UNSIGNED NOT NULL AUTO_INCREMENT,
  user_id BIGINT UNSIGNED NULL,
  name VARCHAR(200) NOT NULL,
  description TEXT NULL,
  status VARCHAR(32) NOT NULL DEFAULT 'active' COMMENT 'active/archived 等',
  request_key VARCHAR(128) NULL COMMENT 'Idempotency-Key，用于创建请求幂等',
  created_at DATETIME(3) NOT NULL DEFAULT CURRENT_TIMESTAMP(3),
  updated_at DATETIME(3) NOT NULL DEFAULT CURRENT_TIMESTAMP(3) ON UPDATE CURRENT_TIMESTAMP(3),
  PRIMARY KEY (id),
  UNIQUE KEY uk_projects_request_key (request_key),
  KEY idx_projects_user_id (user_id),
  KEY idx_projects_created_at (created_at),
  CONSTRAINT fk_projects_user FOREIGN KEY (user_id) REFERENCES users (id) ON DELETE SET NULL
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci COMMENT='LumaCraft 项目';

-- 素材表：对象存储中的原图/成片元数据；object_key 唯一保证预签名请求幂等。
CREATE TABLE IF NOT EXISTS assets (
  id BIGINT UNSIGNED NOT NULL AUTO_INCREMENT,
  project_id BIGINT UNSIGNED NOT NULL,
  object_key VARCHAR(512) NOT NULL COMMENT 'OBS 对象键或本地存储相对路径',
  file_name VARCHAR(255) NOT NULL COMMENT '原始文件名（仅展示，不参与路径）',
  content_type VARCHAR(128) NULL,
  size_bytes BIGINT UNSIGNED NULL,
  status VARCHAR(32) NOT NULL DEFAULT 'pending' COMMENT 'pending/uploaded',
  created_at DATETIME(3) NOT NULL DEFAULT CURRENT_TIMESTAMP(3),
  updated_at DATETIME(3) NOT NULL DEFAULT CURRENT_TIMESTAMP(3) ON UPDATE CURRENT_TIMESTAMP(3),
  PRIMARY KEY (id),
  UNIQUE KEY uk_assets_object_key (object_key),
  KEY idx_assets_project_created (project_id, created_at),
  CONSTRAINT fk_assets_project FOREIGN KEY (project_id) REFERENCES projects (id) ON DELETE CASCADE
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci COMMENT='LumaCraft 素材元数据';
