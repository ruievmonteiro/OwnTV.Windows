
---
name: owntv-architecture
description: >
  OwnTV.Windows architecture guidance. Use when investigating or
  modifying application architecture, WPF components, dependency
  injection, navigation, services, asynchronous operations,
  interfaces or cross-module dependencies.
---

# OwnTV.Windows Architecture Guidelines

## 1. Objective

Maintain a coherent, maintainable and reliable Windows architecture.

Adapt upstream functionality to the existing Windows architecture.

Do not blindly reproduce upstream implementation patterns.

## 2. Architecture discovery

Before changing architecture:

1. Inspect the solution structure.
2. Identify project responsibilities.
3. Identify existing application layers.
4. Inspect dependency injection and service registration.
5. Inspect interfaces and implementations.
6. Inspect navigation and UI composition.
7. Inspect application lifecycle.
8. Identify existing conventions.
9. Understand dependencies between modules.

Never assume an architectural pattern exists without
confirming it in the source code.

## 3. Windows and WPF requirements

Pay particular attention to:

- UI thread ownership.
- Dispatcher usage.
- Asynchronous operations.
- CancellationToken propagation.
- Resource disposal.
- Window and view lifecycle.
- Data binding.
- Observable state.
- Navigation.
- Localization.
- Exception handling.

Do not perform blocking operations on the UI thread.

Avoid introducing unnecessary Dispatcher calls.

Use asynchronous methods consistently where appropriate.

## 4. Component responsibilities

Each component should have a clear responsibility.

Prefer:

- Small and focused services.
- Explicit dependencies.
- Existing abstractions.
- Testable business logic.
- Clear separation between UI and persistence.
- Consistent error handling.

Avoid:

- God classes.
- Duplicated business logic.
- Circular dependencies.
- Unnecessary abstraction layers.
- Unnecessary static state.
- Service locators when dependency injection already exists.

Do not introduce a new pattern solely for stylistic reasons.

## 5. Dependency management

Before introducing a dependency:

1. Check whether equivalent functionality already exists.
2. Inspect existing NuGet packages.
3. Evaluate whether the framework provides the required functionality.
4. Consider compatibility with the current target framework.
5. Assess maintenance and licensing implications.

Prefer existing project dependencies.

New packages require explicit justification.

Do not add dependencies without user approval.

## 6. Error handling

Follow existing project conventions.

Ensure:

- Exceptions are not silently swallowed.
- Errors are reported with sufficient context.
- Asynchronous failures are observed.
- Cancellation is distinguished from failure.
- Resources are released after failures.
- UI state remains consistent.

Do not expose internal exceptions directly to users
unless appropriate for the existing application design.

## 7. Architectural changes

Before introducing structural modifications:

1. Identify the architectural problem.
2. Inspect existing alternatives.
3. Minimize the number of affected components.
4. Consider backward compatibility.
5. Evaluate testability.
6. Document significant decisions through ADRs.

Prefer incremental modifications over broad refactoring.

## 8. Upstream adaptation

OwnTV_Core and OwnTV_Mobile provide functional references.

Their implementation architecture must not be copied blindly.

Preserve:

- Business rules.
- Observable behavior.
- Data semantics.
- Protocol behavior.

Adapt:

- Platform APIs.
- UI implementation.
- Resource management.
- Dependency injection.
- Persistence technology.
- Asynchronous execution.

## 9. Architecture documentation

When a structural change is made, identify:

- Components affected.
- Responsibilities changed.
- New dependencies.
- Data flow changes.
- Lifecycle changes.
- Relevant tests.
- Relevant ADRs.

Only document architecture that is verified in the source.

## 10. Restrictions

Do not perform unrelated refactoring.

Do not create abstractions without a concrete benefit.

Do not introduce architectural complexity merely
to imitate the upstream implementation.

Preserve established Windows conventions.

Correctness, simplicity and maintainability take priority.
