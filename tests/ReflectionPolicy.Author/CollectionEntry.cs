using System;
using System.Collections.Generic;
using System.Reflection;
namespace ReflectionPolicy.Author;
public static class CollectionEntry
{
    private sealed class Item { public int Value { get; set; } }
    public static Type ItemType() => typeof(Item);
    public static object NewList(Type element) =>
        ConstructorInvoker.Create(typeof(List<>).MakeGenericType(element).GetConstructor(Type.EmptyTypes)!).Invoke();
    public static object NewDictionary(Type element) =>
        ConstructorInvoker.Create(typeof(Dictionary<,>).MakeGenericType(typeof(string), element).GetConstructor(Type.EmptyTypes)!).Invoke();
    public static object NewCapacity() =>
        ConstructorInvoker.Create(typeof(List<Item>).GetConstructor([typeof(int)])!).Invoke(1);
}
