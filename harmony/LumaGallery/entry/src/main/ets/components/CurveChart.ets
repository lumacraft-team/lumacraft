import { CurveMath, CurvePoint } from '../common/Grading';
import { Theme } from '../common/Theme';

function sameCurvePoints(a: CurvePoint[], b: CurvePoint[]): boolean {
  if (a.length !== b.length) {
    return false;
  }
  for (let i = 0; i < a.length; i++) {
    if (Math.abs(a[i].x - b[i].x) > 0.0001 || Math.abs(a[i].y - b[i].y) > 0.0001) {
      return false;
    }
  }
  return true;
}

/**
 * 曲线编辑器（纯 ArkUI 组件，不依赖 Canvas）：
 * - 网格 + Polyline 显示曲线；
 * - 点按空白添加控制点（最多 16 点）；
 * - 拖动控制点调整，双击控制点删除（端点不可删）；
 * - 父组件通过 onChanged 接收归一化后的点集。
 */
@Component
export struct CurveChart {
  @StorageProp('themeVersion') themeVersion: number = 0;
  @Prop @Watch('onPropsChanged') points: CurvePoint[] = [];
  @Prop @Watch('onPropsChanged') channel: number = 0;
  @Prop accent: string = '#22D3EE';
  onChanged: (points: CurvePoint[]) => void = () => {};

  @State local: CurvePoint[] = [];
  @State chartWidth: number = 300;
  @State chartHeight: number = 176;
  @State dragIndex: number = -1;
  @State dragStartX: number = 0;
  @State dragStartY: number = 0;

  aboutToAppear(): void {
    this.local = CurveMath.normalize(this.points);
  }

  onPropsChanged(): void {
    if (!sameCurvePoints(this.local, this.points)) {
      this.local = CurveMath.normalize(this.points);
    }
  }

  private curvePolyline(): Array<Array<number>> {
    const result: Array<Array<number>> = [];
    const segments = 48;
    for (let i = 0; i <= segments; i++) {
      const x = i / segments;
      const y = CurveMath.sample(this.local, x);
      result.push([x * this.chartWidth, (1 - y) * this.chartHeight]);
    }
    return result;
  }

  private pointLeft(index: number): number {
    const point = this.local[index];
    return point.x * this.chartWidth - 24;
  }

  private pointTop(index: number): number {
    const point = this.local[index];
    return (1 - point.y) * this.chartHeight - 24;
  }

  private applyPoints(next: CurvePoint[]): void {
    this.local = next;
    this.onChanged(next);
  }

  private isNearPoint(x: number, y: number): boolean {
    for (let i = 0; i < this.local.length; i++) {
      if (Math.abs(this.local[i].x - x) < 0.035 && Math.abs(this.local[i].y - y) < 0.035) {
        return true;
      }
    }
    return false;
  }

  private addPoint(x: number, y: number): void {
    if (this.local.length >= 16 || this.isNearPoint(x, y)) {
      return;
    }
    const next = CurveMath.addPoint(this.local, Math.min(1, Math.max(0, x)), Math.min(1, Math.max(0, y)));
    this.applyPoints(next);
  }

  private movePoint(index: number, x: number, y: number): void {
    const next = CurveMath.movePoint(this.local, index, x, y);
    this.applyPoints(next);
  }

  private deletePoint(index: number): void {
    const next = CurveMath.removePoint(this.local, index);
    if (next.length !== this.local.length) {
      this.applyPoints(next);
    }
  }

  build() {
    Column({ space: 6 }) {
      Stack() {
        // 横向网格
        ForEach([0, 1, 2, 3, 4], (line: number) => {
          Rect()
            .width('100%')
            .height(1)
            .fill(Theme.BORDER)
            .position({ x: 0, y: line * this.chartHeight / 4 })
        }, (line: number): string => `h${line}`)
        // 纵向网格
        ForEach([0, 1, 2, 3, 4], (line: number) => {
          Rect()
            .width(1)
            .height('100%')
            .fill(Theme.BORDER)
            .position({ x: line * this.chartWidth / 4, y: 0 })
        }, (line: number): string => `v${line}`)

        Polyline({ width: this.chartWidth, height: this.chartHeight })
          .points(this.curvePolyline())
          .stroke(this.accent)
          .strokeWidth(2)
          .fill(Color.Transparent)

        ForEach(this.local, (point: CurvePoint, index: number) => {
          Stack({ alignContent: Alignment.Center }) {
            Circle({ width: 12, height: 12 })
              .fill(index === this.dragIndex ? Theme.TEXT : this.accent)
              .stroke(Theme.BG_DEEP)
              .strokeWidth(1.5)
          }
          .width(48)
          .height(48)
          .position({ x: this.pointLeft(index), y: this.pointTop(index) })
          .gesture(
            GestureGroup(GestureMode.Exclusive,
              TapGesture({ count: 2 })
                .onAction(() => {
                  this.deletePoint(index);
                }),
              PanGesture({ distance: 0 })
                .onActionStart(() => {
                  this.dragIndex = index;
                  this.dragStartX = point.x;
                  this.dragStartY = point.y;
                })
                .onActionUpdate((event: GestureEvent) => {
                  if (this.dragIndex !== index) {
                    return;
                  }
                  const x = this.dragStartX + event.offsetX / Math.max(1, this.chartWidth);
                  const y = this.dragStartY - event.offsetY / Math.max(1, this.chartHeight);
                  this.movePoint(index, x, y);
                })
                .onActionEnd(() => {
                  this.dragIndex = -1;
                })
            )
          )
        }, (point: CurvePoint, index: number): string => `p${index}`)
      }
      .width('100%')
      .height(this.chartHeight)
      .backgroundColor(Theme.SURFACE_HIGH)
      .borderRadius(8)
      .clip(true)
      .onAreaChange((_oldArea: Area, newArea: Area) => {
        const width = Number(newArea.width);
        const height = Number(newArea.height);
        if (Number.isFinite(width) && width > 0) {
          this.chartWidth = width;
        }
        if (Number.isFinite(height) && height > 0) {
          this.chartHeight = height;
        }
      })
      .gesture(
        TapGesture({ count: 1 })
          .onAction((event: GestureEvent) => {
            if (event.fingerList.length === 0) {
              return;
            }
            const localX = event.fingerList[0].localX / Math.max(1, this.chartWidth);
            const localY = 1 - event.fingerList[0].localY / Math.max(1, this.chartHeight);
            this.addPoint(localX, localY);
          })
      )

      Row() {
        Text('点按添加 · 拖动调整 · 双击删除')
          .fontSize(10)
          .fontColor(Theme.TEXT_MUTED)
        Blank()
        Text(`${this.local.length} / 16 点`)
          .fontSize(10)
          .fontColor(Theme.TEXT_MUTED)
      }
      .width('100%')
    }
    .width('100%')
  }
}
