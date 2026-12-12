namespace CqrsLens;

/// <summary>What a measured non-handler type is. When several apply, the first in declaration order wins (see docs/design/component-metrics.md).</summary>
public enum ComponentKind { DbContext, Controller, Endpoint, AggregateRoot, Entity, Service }
