import { For } from "solid-js";
import {
  POSITION_COLUMN_LABELS,
  type PositionColumnId,
  type PositionColumnPreference,
} from "../lib/tablePreferences";

interface Props {
  columns: PositionColumnPreference[];
  onClose: () => void;
  onReset: () => void;
  onToggle: (id: PositionColumnId) => void;
  onMove: (id: PositionColumnId, direction: -1 | 1) => void;
  onWidth: (id: PositionColumnId, width: number) => void;
}

export default function PositionColumnSettings(props: Props) {
  return (
    <div class="column-settings-popover" role="dialog" aria-label="持仓列设置">
      <div class="column-settings-head">
        <div>
          <span class="eyebrow">COLUMNS</span>
          <h3>持仓列设置</h3>
        </div>
        <button type="button" class="icon-button" aria-label="关闭列设置" onClick={props.onClose}>
          ×
        </button>
      </div>
      <div class="column-settings-list">
        <For each={props.columns}>
          {(column, index) => (
            <div class="column-settings-row">
              <label>
                <input
                  type="checkbox"
                  checked={column.visible}
                  onChange={() => props.onToggle(column.id)}
                />
                <span>{POSITION_COLUMN_LABELS[column.id]}</span>
              </label>
              <input
                class="column-width-input"
                type="number"
                min="48"
                max="320"
                value={column.width}
                aria-label={`${POSITION_COLUMN_LABELS[column.id]}列宽`}
                onInput={(event) => props.onWidth(column.id, Number(event.currentTarget.value))}
              />
              <button
                type="button"
                class="table-action"
                disabled={index() === 0}
                onClick={() => props.onMove(column.id, -1)}
              >
                ↑
              </button>
              <button
                type="button"
                class="table-action"
                disabled={index() === props.columns.length - 1}
                onClick={() => props.onMove(column.id, 1)}
              >
                ↓
              </button>
            </div>
          )}
        </For>
      </div>
      <div class="column-settings-actions">
        <button type="button" class="ghost-button" onClick={props.onReset}>
          恢复默认
        </button>
        <button type="button" class="ghost-button" onClick={props.onClose}>
          完成
        </button>
      </div>
    </div>
  );
}
