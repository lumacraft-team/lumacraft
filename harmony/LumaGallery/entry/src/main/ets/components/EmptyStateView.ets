import { Theme } from '../common/Theme';

/** 统一空状态：抽象品牌图形 + 文案 + 可选动作，不依赖外部图片。 */
@Component
export struct EmptyStateView {
  @StorageProp('themeVersion') themeVersion: number = 0;
  @Prop title: string = '暂无内容';
  @Prop subtitle: string = '';
  @Prop actionLabel: string = '';
  onAction: () => void = () => {};

  build() {
    Column({ space: 14 }) {
      Stack({ alignContent: Alignment.Center }) {
        Circle({ width: 88, height: 88 })
          .fill(Theme.SURFACE_HIGH)
          .stroke(Theme.BORDER)
          .strokeWidth(1)
        Circle({ width: 58, height: 58 })
          .fill(Theme.SURFACE)
        Text('L')
          .fontSize(28)
          .fontWeight(FontWeight.Bold)
          .fontColor(Theme.ACCENT_CYAN)
      }

      Text(this.title)
        .fontSize(17)
        .fontWeight(FontWeight.Medium)
        .fontColor(Theme.TEXT)
        .textAlign(TextAlign.Center)

      if (this.subtitle.length > 0) {
        Text(this.subtitle)
          .fontSize(13)
          .fontColor(Theme.TEXT_SECONDARY)
          .textAlign(TextAlign.Center)
          .lineHeight(20)
          .padding({ left: 12, right: 12 })
      }

      if (this.actionLabel.length > 0) {
        Button(this.actionLabel)
          .fontSize(14)
          .fontColor(Theme.ON_ACCENT)
          .backgroundColor(Theme.ACCENT_CYAN)
          .type(ButtonType.Capsule)
          .height(40)
          .padding({ left: 22, right: 22 })
          .margin({ top: 4 })
          .onClick(() => {
            this.onAction();
          })
      }
    }
    .width('100%')
    .height('100%')
    .justifyContent(FlexAlign.Center)
    .alignItems(HorizontalAlign.Center)
    .padding(24)
  }
}
