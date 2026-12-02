import { Theme } from '../common/Theme';

const WHEEL_SIZE: number = 96;
const RING_RADIUS: number = 38;
const HUE_COLORS: string[] = [
  '#FF5A5A', '#FF9F45', '#FFD93D', '#8BE04E', '#36D399', '#2DD4BF',
  '#38BDF8', '#5B8DEF', '#8B5CF6', '#D946EF', '#FB7185', '#F43F5E'
];

/**
 * 三向色轮的单个“轮盘”：
 * - 外圈 12 个色相点用于视觉定位；
 * - 拖动改变色相（角度）与强度（半径）；
 * - 具体 Lift/Gamma/Gain 语义由父组件决定，组件只回传 hue/strength。
 */
@Component
export struct ColorWheelPad {
  @StorageProp('themeVersion') themeVersion: number = 0;
  @Prop label: string = 'Lift';
  @Prop hue: number = 0;
  @Prop strength: number = 0;
  onChanged: (hue: number, strength: number) => void = () => {};

  private dotLeft(index: number): number {
    const angle = index * Math.PI * 2 / HUE_COLORS.length - Math.PI / 2;
    return WHEEL_SIZE / 2 + Math.cos(angle) * RING_RADIUS - 5;
  }

  private dotTop(index: number): number {
    const angle = index * Math.PI * 2 / HUE_COLORS.length - Math.PI / 2;
    return WHEEL_SIZE / 2 + Math.sin(angle) * RING_RADIUS - 5;
  }

  private knobLeft(): number {
    const rad = this.hue * Math.PI / 180;
    const radius = RING_RADIUS * Math.min(100, Math.max(0, this.strength)) / 100;
    return WHEEL_SIZE / 2 + Math.cos(rad) * radius - 7;
  }

  private knobTop(): number {
    const rad = this.hue * Math.PI / 180;
    const radius = RING_RADIUS * Math.min(100, Math.max(0, this.strength)) / 100;
    return WHEEL_SIZE / 2 + Math.sin(rad) * radius - 7;
  }

  private handleTouch(event: TouchEvent): void {
    if (event.touches.length === 0) {
      return;
    }
    if (event.type !== TouchType.Down && event.type !== TouchType.Move) {
      return;
    }
    const x = event.touches[0].x - WHEEL_SIZE / 2;
    const y = event.touches[0].y - WHEEL_SIZE / 2;
    const distance = Math.sqrt(x * x + y * y);
    let angle = Math.atan2(y, x) * 180 / Math.PI;
    if (angle < 0) {
      angle += 360;
    }
    const strength = Math.min(100, Math.max(0, distance / RING_RADIUS * 100));
    this.onChanged(Math.round(angle), Math.round(strength));
  }

  build() {
    Column({ space: 5 }) {
      Stack() {
        Circle({ width: WHEEL_SIZE, height: WHEEL_SIZE })
          .fill(Theme.SURFACE_HIGH)
          .stroke(Theme.BORDER_STRONG)
          .strokeWidth(1)

        ForEach(HUE_COLORS, (color: string, index: number) => {
          Circle({ width: 10, height: 10 })
            .fill(color)
            .position({ x: this.dotLeft(index), y: this.dotTop(index) })
        }, (color: string, index: number): string => `hue_${index}`)

        Circle({ width: 8, height: 8 })
          .fill(Theme.TEXT_MUTED)

        Circle({ width: 14, height: 14 })
          .fill(Theme.TEXT)
          .stroke(Theme.BG_DEEP)
          .strokeWidth(2)
          .position({ x: this.knobLeft(), y: this.knobTop() })
      }
      .width(WHEEL_SIZE)
      .height(WHEEL_SIZE)
      .onTouch((event: TouchEvent) => {
        this.handleTouch(event);
      })

      Text(this.label)
        .fontSize(11)
        .fontWeight(FontWeight.Medium)
        .fontColor(Theme.TEXT)
      Text(`${Math.round(this.hue)}° · ${Math.round(this.strength)}`)
        .fontSize(9)
        .fontColor(Theme.TEXT_MUTED)
    }
    .width(104)
    .alignItems(HorizontalAlign.Center)
  }
}
