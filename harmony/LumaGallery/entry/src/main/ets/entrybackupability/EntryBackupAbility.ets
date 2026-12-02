import { BackupExtensionAbility, BundleVersion } from '@kit.CoreFileKit';
import { Logger } from '../common/Logger';

/**
 * 备份扩展（标准 Stage 工程模板）。
 * 本应用不上传媒体原图；系统备份仅包含应用自身配置与整理缓存。
 */
export default class EntryBackupAbility extends BackupExtensionAbility {
  async onBackup(): Promise<void> {
    Logger.info('EntryBackupAbility onBackup');
  }

  async onRestore(bundleVersion: BundleVersion): Promise<void> {
    try {
      Logger.info(`EntryBackupAbility onRestore: ${JSON.stringify(bundleVersion)}`);
    } catch (err) {
      Logger.info('EntryBackupAbility onRestore');
    }
  }
}
