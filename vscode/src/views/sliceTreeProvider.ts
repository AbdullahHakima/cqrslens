import * as vscode from 'vscode';
import { buildSliceTree, type SliceNode } from '../model/sliceTree';
import type { ScanResult } from '../session';

const Icons: Readonly<Record<SliceNode['kind'], string>> = {
  group: 'folder',
  request: 'symbol-event',
  event: 'broadcast',
  handler: 'symbol-method',
  validator: 'shield',
  endpoint: 'globe',
  failurePath: 'warning',
  missing: 'circle-slash',
};

export class SliceTreeProvider implements vscode.TreeDataProvider<SliceNode> {
  private readonly changed = new vscode.EventEmitter<SliceNode | undefined>();
  readonly onDidChangeTreeData = this.changed.event;
  private roots: SliceNode[] = [];
  private parents = new Map<SliceNode, SliceNode>();
  private locationRoot = '';

  update(result: ScanResult | undefined): void {
    this.roots = result === undefined ? [] : buildSliceTree(result.report);
    this.parents = new Map();
    const index = (node: SliceNode): void => {
      for (const child of node.children) {
        this.parents.set(child, node);
        index(child);
      }
    };
    this.roots.forEach(index);
    this.locationRoot = result?.locationRoot ?? '';
    this.changed.fire(undefined);
  }

  getChildren(element?: SliceNode): SliceNode[] {
    return element === undefined ? this.roots : [...element.children];
  }

  getParent(node: SliceNode): SliceNode | undefined {
    return this.parents.get(node);
  }

  getTreeItem(node: SliceNode): vscode.TreeItem {
    const collapsible =
      node.children.length === 0
        ? vscode.TreeItemCollapsibleState.None
        : node.kind === 'group'
          ? vscode.TreeItemCollapsibleState.Expanded
          : vscode.TreeItemCollapsibleState.Collapsed;
    const item = new vscode.TreeItem(node.label, collapsible);
    item.contextValue = node.kind;
    if (node.description !== undefined) item.description = node.description;
    if (node.tooltip !== undefined) item.tooltip = node.tooltip;
    item.iconPath = new vscode.ThemeIcon(Icons[node.kind]);
    if (node.location !== undefined) {
      item.command = { command: 'noctua.openLocation', title: 'Open source', arguments: [this.locationRoot, node.location] };
    }
    return item;
  }

  dispose(): void {
    this.changed.dispose();
  }
}
