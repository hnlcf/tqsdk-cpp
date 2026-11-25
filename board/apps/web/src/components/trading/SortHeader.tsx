import type { SortDirection } from "../../lib/tablePreferences";

interface Props {
  label: string;
  active: boolean;
  direction?: SortDirection;
  onClick: () => void;
  class?: string;
}

export default function SortHeader(props: Props) {
  return (
    <th
      class={`${props.active ? "sorted" : ""} ${props.class ?? ""}`.trim()}
      aria-sort={
        !props.active
          ? "none"
          : props.direction === "asc"
            ? "ascending"
            : "descending"
      }
    >
      <button
        type="button"
        class="table-sort"
        title={`按${props.label}排序`}
        onClick={props.onClick}
      >
        {props.label}
        <span class="table-sort-arrow" aria-hidden="true">
          {props.active ? (props.direction === "asc" ? "↑" : "↓") : "↕"}
        </span>
      </button>
    </th>
  );
}
