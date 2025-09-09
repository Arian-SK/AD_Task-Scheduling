using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

// --- Data Models for Input JSON ---
// These classes are designed to match the structure of the input JSON file.
// The [JsonPropertyName] attribute is used to map JSON keys (like "cpu_capacity")
// to C# property names (like "CpuCapacity").

public class TaskInfo
{
    [JsonPropertyName("id")]
    public string Id { get; set; }

    [JsonPropertyName("cpu")]
    public double Cpu { get; set; }

    [JsonPropertyName("ram")]
    public double Ram { get; set; }

    [JsonPropertyName("deadline")]
    public double Deadline { get; set; }
}

public class NodeInfo
{
    [JsonPropertyName("id")]
    public string Id { get; set; }

    [JsonPropertyName("cpu_capacity")]
    public double CpuCapacity { get; set; }

    [JsonPropertyName("ram_capacity")]
    public double RamCapacity { get; set; }
}

public class InputData
{
    [JsonPropertyName("tasks")]
    public List<TaskInfo> Tasks { get; set; }

    [JsonPropertyName("nodes")]
    public List<NodeInfo> Nodes { get; set; }

    [JsonPropertyName("exec_cost")]
    public Dictionary<string, Dictionary<string, double>> ExecCost { get; set; }
}

// --- Data Model for Output JSON ---

public class AssignmentResult
{
    [JsonPropertyName("assignments")]
    public Dictionary<string, string> Assignments { get; set; }

    [JsonPropertyName("total_cost")]
    public double TotalCost { get; set; }

    [JsonPropertyName("error")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] // Don't include error field if it's null
    public string Error { get; set; }
}


// --- Core MCMF Logic ---

/// <summary>
/// Represents an edge in the flow network.
/// In the residual graph, the capacity of this edge decreases as flow is pushed,
/// and the capacity of its reverse edge increases.
/// </summary>
public class Edge
{
    public string From { get; }
    public string To { get; }
    public int Capacity { get; }
    public double Cost { get; }
    public int Flow { get; set; }
    public Edge ReverseEdge { get; set; }

    public Edge(string from, string to, int capacity, double cost)
    {
        From = from;
        To = to;
        Capacity = capacity;
        Cost = cost;
        Flow = 0;
    }

    public int ResidualCapacity => Capacity - Flow;
}

public class McmfAllocator
{
    private const string SourceId = "S";
    private const string SinkId = "K";

    private readonly List<TaskInfo> _tasks;
    private readonly List<NodeInfo> _nodes;
    private readonly Dictionary<string, Dictionary<string, double>> _execCost;
    private readonly Dictionary<string, List<Edge>> _graph = new();
    private readonly List<string> _nodeIds = new();

    public McmfAllocator(InputData data)
    {
        _tasks = data.Tasks;
        _nodes = data.Nodes;
        _execCost = data.ExecCost;
    }

    /// <summary>
    /// Solves the task allocation problem using the Minimum Cost Maximum Flow algorithm.
    /// It uses the Successive Shortest Path algorithm with Bellman-Ford to find augmenting paths.
    /// </summary>
    /// <returns>An AssignmentResult containing the task assignments and total cost.</returns>
    public AssignmentResult Solve()
    {
        BuildGraph();

        double totalCost = 0;
        int totalFlow = 0;

        // Loop until no more augmenting paths can be found from source to sink.
        while (true)
        {
            // Find the shortest path in the residual graph using Bellman-Ford.
            var (predecessors, distances) = BellmanFord();

            // If the sink is not reachable, we are done.
            if (!predecessors.ContainsKey(SinkId) || predecessors[SinkId] == null)
            {
                break;
            }

            // Determine the bottleneck capacity of the found path.
            int pathFlow = int.MaxValue;
            string currentNode = SinkId;
            while (currentNode != SourceId)
            {
                Edge edge = predecessors[currentNode];
                pathFlow = Math.Min(pathFlow, edge.ResidualCapacity);
                currentNode = edge.From;
            }

            // Augment flow along the path.
            currentNode = SinkId;
            while (currentNode != SourceId)
            {
                Edge edge = predecessors[currentNode];
                edge.Flow += pathFlow;
                edge.ReverseEdge.Flow -= pathFlow; // Update the reverse edge
                currentNode = edge.From;
            }

            // Update total flow and cost.
            totalFlow += pathFlow;
            totalCost += pathFlow * distances[SinkId];
        }

        // After the algorithm, check if all tasks were assigned.
        if (totalFlow < _tasks.Count)
        {
            return new AssignmentResult { Error = "Not all tasks could be assigned due to resource constraints." };
        }

        // Extract the final assignments from the graph flow.
        var assignments = new Dictionary<string, string>();
        foreach (var task in _tasks)
        {
            // An assignment exists if there is flow from a task node to a compute node.
            var assignedEdge = _graph[task.Id].FirstOrDefault(e => e.Flow > 0);
            if (assignedEdge != null)
            {
                assignments[task.Id] = assignedEdge.To;
            }
        }

        return new AssignmentResult
        {
            Assignments = assignments,
            TotalCost = totalCost
        };
    }

    /// <summary>
    /// Builds the flow network graph based on the input tasks, nodes, and costs.
    /// The graph structure is: Source -> Tasks -> Nodes -> Sink.
    /// </summary>
    private void BuildGraph()
    {
        // Add all node identifiers to a list and initialize the adjacency list.
        _nodeIds.Add(SourceId);
        _nodeIds.Add(SinkId);
        _nodeIds.AddRange(_tasks.Select(t => t.Id));
        _nodeIds.AddRange(_nodes.Select(n => n.Id));

        foreach (var nodeId in _nodeIds)
        {
            _graph[nodeId] = new List<Edge>();
        }

        // 1. Edges from Source to Tasks
        // Each task needs to be assigned once, so capacity is 1. Cost is 0.
        foreach (var task in _tasks)
        {
            AddEdge(SourceId, task.Id, 1, 0);
        }

        // 2. Edges from Tasks to Nodes
        // An edge exists if a node can handle the task's resource requirements.
        // Capacity is 1 (one-to-one assignment). Cost is the execution cost.
        foreach (var task in _tasks)
        {
            foreach (var node in _nodes)
            {
                if (task.Cpu <= node.CpuCapacity && task.Ram <= node.RamCapacity &&
                    _execCost.TryGetValue(task.Id, out var nodeCosts) &&
                    nodeCosts.TryGetValue(node.Id, out var cost))
                {
                    AddEdge(task.Id, node.Id, 1, cost);
                }
            }
        }

        // 3. Edges from Nodes to Sink
        // Capacity is the estimated maximum number of tasks a node can handle.
        // This is a heuristic to limit the number of assignments to a node.
        foreach (var node in _nodes)
        {
            // This logic replicates the Python script's estimation.
            // It might be more robust to model node capacity directly (e.g., total CPU/RAM as capacity).
            var minCpu = _tasks.Where(t => t.Cpu > 0).Select(t => t.Cpu).DefaultIfEmpty(1).Min();
            var minRam = _tasks.Where(t => t.Ram > 0).Select(t => t.Ram).DefaultIfEmpty(1).Min();

            int maxTasksByCpu = (int)(node.CpuCapacity / minCpu);
            int maxTasksByRam = (int)(node.RamCapacity / minRam);

            int capacity = Math.Min(Math.Min(maxTasksByCpu, maxTasksByRam), _tasks.Count);

            if (capacity > 0)
            {
                AddEdge(node.Id, SinkId, capacity, 0);
            }
        }
    }

    /// <summary>
    /// Helper function to add a forward and its corresponding reverse edge to the graph.
    /// This is essential for managing the residual graph.
    /// </summary>
    private void AddEdge(string from, string to, int capacity, double cost)
    {
        var forwardEdge = new Edge(from, to, capacity, cost);
        var reverseEdge = new Edge(to, from, 0, -cost); // Reverse edge has 0 capacity and negative cost

        forwardEdge.ReverseEdge = reverseEdge;
        reverseEdge.ReverseEdge = forwardEdge;

        _graph[from].Add(forwardEdge);
        _graph[to].Add(reverseEdge);
    }

    /// <summary>
    /// Implements the Bellman-Ford algorithm to find the shortest path from source to all other nodes
    /// in the residual graph. The "length" of a path is its total cost.
    /// </summary>
    /// <returns>A tuple containing a dictionary of predecessors (the path) and a dictionary of distances (costs).</returns>
    private (Dictionary<string, Edge> predecessors, Dictionary<string, double> distances) BellmanFord()
    {
        var distances = _nodeIds.ToDictionary(n => n, n => double.PositiveInfinity);
        var predecessors = _nodeIds.ToDictionary(n => n, n => (Edge)null);

        distances[SourceId] = 0;

        // Relax edges repeatedly. Iterate |V|-1 times.
        for (int i = 0; i < _nodeIds.Count - 1; i++)
        {
            foreach (var u in _nodeIds)
            {
                // Bellman-Ford can't start from an unreachable node
                if (distances[u] == double.PositiveInfinity) continue;

                foreach (var edge in _graph[u])
                {
                    // If there is residual capacity and we found a shorter path...
                    if (edge.ResidualCapacity > 0 && distances[u] + edge.Cost < distances[edge.To])
                    {
                        //...update the distance and predecessor.
                        distances[edge.To] = distances[u] + edge.Cost;
                        predecessors[edge.To] = edge;
                    }
                }
            }
        }

        // Note: A check for negative-cost cycles is normally part of Bellman-Ford.
        // For this specific graph construction, they are not expected, so it's omitted for simplicity.

        return (predecessors, distances);
    }
}


public class Program
{
    public static void Main(string[] args)
    {
        InputData inputData = null;
        try
        {
            // Read input from a file specified as a command-line argument, or from standard input.
            string jsonString = args.Length > 0 ? File.ReadAllText(args[0]) : Console.In.ReadToEnd();
            inputData = JsonSerializer.Deserialize<InputData>(jsonString);
        }
        catch (Exception ex)
        {
            PrintJsonError($"Failed to read or parse input: {ex.Message}");
            return;
        }

        // Validate the parsed input data.
        string validationError = ValidateInput(inputData);
        if (validationError != null)
        {
            PrintJsonError(validationError);
            return;
        }

        // Create the allocator and run the algorithm.
        var allocator = new McmfAllocator(inputData);
        var result = allocator.Solve();

        // Print the final result as a nicely formatted JSON.
        var options = new JsonSerializerOptions { WriteIndented = true };
        string jsonOutput = JsonSerializer.Serialize(result, options);
        Console.WriteLine(jsonOutput);
    }

    /// <summary>
    /// Validates the structure and content of the input data.
    /// </summary>
    /// <returns>An error message string if validation fails, otherwise null.</returns>
    private static string ValidateInput(InputData data)
    {
        if (data?.Tasks == null || data.Nodes == null || data.ExecCost == null)
            return "Input must contain 'tasks', 'nodes', and 'exec_cost'";

        foreach (var task in data.Tasks)
        {
            if (string.IsNullOrEmpty(task.Id)) return "Each task must have a non-empty 'id'";
            if (task.Cpu < 0 || task.Ram < 0) return $"Task {task.Id} has invalid resource requirements";

            if (!data.ExecCost.ContainsKey(task.Id))
                return $"Execution cost for task {task.Id} is missing";
        }

        foreach (var node in data.Nodes)
        {
            if (string.IsNullOrEmpty(node.Id)) return "Each node must have a non-empty 'id'";
            if (node.CpuCapacity < 0 || node.RamCapacity < 0) return $"Node {node.Id} has invalid capacity";
        }

        return null; // Validation passed
    }

    /// <summary>
    /// Helper to print an error message in the expected JSON format.
    /// </summary>
    private static void PrintJsonError(string message)
    {
        var errorResult = new { error = message };
        var options = new JsonSerializerOptions { WriteIndented = true };
        Console.WriteLine(JsonSerializer.Serialize(errorResult, options));
        Environment.Exit(1);
    }
}