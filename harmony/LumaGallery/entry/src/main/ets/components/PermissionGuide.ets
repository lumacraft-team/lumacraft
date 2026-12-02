import { Theme } from '../common/Theme';

/**
 * 权限被拒引导页。
 * 系统不允许应用自行跳转到具体权限设置页（设备差异大），
 * 这里给出明确路径文案；TODO: 后续可按设备适配 deep link。
 */
@Component
export struct PermissionGuide {
  @StorageProp('themeVersion') themeVersion: number = 0;
  @Prop requesting: boolean = false;
  @Prop message: string = '';
  onRequest: () => void = () => {};

  @Builder
  Bullet(text: string) {
    Row({ space: 10 }) {
      Circle({ width: 6, height: 6 })
        .fill(Theme.ACCENT_CYAN)
      Text(text)
        .fontSize(13)
        .fontColor(Theme.TEXT_SECONDARY)
        .lineHeight(20)
        .layoutWeight(1)
    }
    .width('100%')
    .alignItems(VerticalAlign.Top)
  }

  build() {
    Scroll() {
      Column({ space: 18 }) {
        Stack({ alignContent: Alignment.Center }) {
          Circle({ width: 104, height: 104 })
            .fill(Theme.SURFACE_HIGH)
            .stroke(Theme.BORDER)
            .strokeWidth(1)
          Circle({ width: 78, height: 78 })
            .fill(Theme.SURFACE)
          Circle({ width: 46, height: 46 })
            .fill(Theme.ACCENT_PURPLE)
            .opacity(0.22)
          Text('!')
            .fontSize(30)
            .fontWeight(FontWeight.Bold)
            .fontColor(Theme.ACCENT_CYAN)
        }
        .margin({ top: 36 })

        Text('需要访问你的相册')
          .fontSize(24)
          .fontWeight(FontWeight.Bold)
          .fontColor(Theme.TEXT)
          .textAlign(TextAlign.Center)

        Text('LumaCraft 相册只在本机读取照片与视频，用于时间线、相册和自动整理，不上传原图。')
          .fontSize(14)
          .fontColor(Theme.TEXT_SECONDARY)
          .textAlign(TextAlign.Center)
          .lineHeight(22)
          .padding({ left: 8, right: 8 })

        Column({ space: 12 }) {
          this.Bullet('读取照片与视频，生成缩略图时间线')
          this.Bullet('计算感知哈希、清晰度与截图特征，完成本地整理')
          this.Bullet('编辑结果另存为新副本，不覆盖原图')
        }
        .width('100%')
        .padding(16)
        .backgroundColor(Theme.SURFACE)
        .borderRadius(Theme.RADIUS_CARD)
        .border({ width: 1, color: Theme.BORDER })

        Button() {
          Row({ space: 10 }) {
            if (this.requesting) {
              LoadingProgress()
                .width(18)
                .height(18)
                .color(Theme.ON_ACCENT)
            }
            Text(this.requesting ? '正在请求权限…' : '允许访问相册')
              .fontSize(15)
              .fontWeight(FontWeight.Medium)
              .fontColor(Theme.ON_ACCENT)
          }
        }
        .width('100%')
        .height(48)
        .backgroundColor(Theme.ACCENT_CYAN)
        .borderRadius(24)
        .enabled(!this.requesting)
        .onClick(() => {
          if (!this.requesting) {
            this.onRequest();
          }
        })

        if (this.message.length > 0) {
          Text(this.message)
            .fontSize(12)
            .fontColor(Theme.DANGER)
            .textAlign(TextAlign.Center)
            .lineHeight(18)
        }

        Column({ space: 8 }) {
          Text('已拒绝且不再询问？')
            .fontSize(13)
            .fontWeight(FontWeight.Medium)
            .fontColor(Theme.TEXT)
          Text('请前往：设置 > 应用和元服务 > LumaCraft 相册 > 权限 > 照片和视频，改为「允许访问所有」，然后返回应用。')
            .fontSize(12)
            .fontColor(Theme.TEXT_SECONDARY)
            .lineHeight(19)
        }
        .width('100%')
        .padding(16)
        .backgroundColor(Theme.SURFACE)
        .borderRadius(Theme.RADIUS_CARD)
        .border({ width: 1, color: Theme.BORDER })

        Text('权限说明：READ_IMAGEVIDEO 仅用于读取媒体库；整理算法全部在端侧运行。')
          .fontSize(11)
          .fontColor(Theme.TEXT_MUTED)
          .textAlign(TextAlign.Center)
          .lineHeight(17)
          .margin({ bottom: 28 })
      }
      .width('100%')
      .padding({ left: Theme.PAGE_PADDING, right: Theme.PAGE_PADDING })
      .alignItems(HorizontalAlign.Center)
    }
    .width('100%')
    .height('100%')
    .scrollBar(BarState.Off)
    .backgroundColor(Theme.BG)
  }
}
