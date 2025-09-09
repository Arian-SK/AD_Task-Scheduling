using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

// --- Data Models for Input JSON ---
// These classes match the input JSON structure for Phase 2, which includes new fields
// for time-aware scheduling and dependencies.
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

public class Dependency
{
    [JsonPropertyName("before")]
    public string Before { get; set; }

    [JsonPropertyName("after")]
    public string After { get; set; }
}

public class InputDataPhase2
{
    [JsonPropertyName("tasks")]
    public List<TaskInfo> Tasks { get; set; }

    [JsonPropertyName("nodes")]
    public List<NodeInfo> Nodes { get; set; }

    [JsonPropertyName("exec_cost")]
    public Dictionary<string, Dictionary<string, double>> ExecCost { get; set; }

    [JsonPropertyName("time_slots")]
    public List<int> TimeSlots { get; set; }

    [JsonPropertyName("node_capacity_per_time")]
    public Dictionary<string, Dictionary<string, Dictionary<string, double>>> NodeCapacityPerTime { get; set; }

    [JsonPropertyName("dependencies")]
    public List<Dependency> Dependencies { get; set; }

    [JsonPropertyName("task_duration")]
    public Dictionary<string, double> TaskDuration { get; set; }
}

// --- Data Models for Output JSON ---
public class ScheduleEntry
{
    [JsonPropertyName("node")]
    public string Node { get; set; }

    [JsonPropertyName("start_time")]
    public double StartTime { get; set; }
}

public class OutputResult
{
    [JsonPropertyName("schedule")]
    public Dictionary<string, ScheduleEntry> Schedule { get; set; }

    [JsonPropertyName("valid")]
    public string Valid { get; set; }

    [JsonPropertyName("error")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string Error { get; set; }

    [JsonPropertyName("total_cost")]
    public double TotalCost { get; set; }
}

// --- Core MCMF and Scheduling Logic (Phase 2) ---
public class McmfScheduler
{
    private const string SourceId = "SOURCE";
    private const string SinkId = "SINK";

    private readonly InputDataPhase2 _data;
    private readonly Dictionary<string, List<Edge>> _graph = new();
    private readonly List<string> _nodeIds = new();

    // Represents an edge in the flow network.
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

    public McmfScheduler(InputDataPhase2 data)
    {
        _data = data;
    }

    // Main method to solve the task allocation and scheduling problem.
    public OutputResult Solve()
    {
        // Step 1: Perform task-to-node allocation using MCMF.
        var (assignments, totalCost) = AssignTasks();
        if (assignments.Count == 0)
        {
            return new OutputResult { Error = "Failed to assign tasks.", Valid = "false", TotalCost = 0, Schedule = new Dictionary<string, ScheduleEntry>() };
        }

        // Step 2: Perform local scheduling on each node with time constraints and dependencies.
        var (schedule, isValid) = ScheduleTasks(assignments);
        if (!isValid)
        {
            return new OutputResult { Error = "Failed to schedule tasks due to time or dependency constraints.", Valid = "false", TotalCost = totalCost, Schedule = schedule };
        }

        return new OutputResult
        {
            Schedule = schedule,
            Valid = "true",
            TotalCost = totalCost
        };
    }

    // Replicates the MCMF task assignment logic from the Python code.
    private (Dictionary<string, string> assignments, double totalCost) AssignTasks()
    {
        BuildGraph();
        double totalCost = 0;
        int totalFlow = 0;
        var assignments = new Dictionary<string, string>();

        while (true)
        {
            var (predecessors, distances) = BellmanFord();
            if (predecessors == null || !predecessors.ContainsKey(SinkId) || predecessors[SinkId] == null)
            {
                break;
            }

            int pathFlow = int.MaxValue;
            string currentNode = SinkId;
            while (currentNode != SourceId)
            {
                Edge edge = predecessors[currentNode];
                pathFlow = Math.Min(pathFlow, edge.ResidualCapacity);
                currentNode = edge.From;
            }

            currentNode = SinkId;
            while (currentNode != SourceId)
            {
                Edge edge = predecessors[currentNode];
                edge.Flow += pathFlow;
                edge.ReverseEdge.Flow -= pathFlow;
                currentNode = edge.From;
            }

            totalFlow += pathFlow;
            totalCost += pathFlow * distances[SinkId];
        }

        if (totalFlow < _data.Tasks.Count)
        {
            return (new Dictionary<string, string>(), 0);
        }

        foreach (var task in _data.Tasks)
        {
            var assignedEdge = _graph[task.Id].FirstOrDefault(e => _data.Nodes.Any(n => n.Id == e.To) && e.Flow > 0);
            if (assignedEdge != null)
            {
                assignments[task.Id] = assignedEdge.To;
            }
        }

        return (assignments, totalCost);
    }

    private (Dictionary<string, Edge> predecessors, Dictionary<string, double> distances) BellmanFord()
    {
        var distances = _nodeIds.ToDictionary(n => n, n => double.PositiveInfinity);
        var predecessors = _nodeIds.ToDictionary(n => n, n => (Edge)null);

        distances[SourceId] = 0;

        for (int i = 0; i < _nodeIds.Count - 1; i++)
        {
            foreach (var u in _nodeIds)
            {
                if (distances[u] == double.PositiveInfinity) continue;

                if (_graph.TryGetValue(u, out var edges))
                {
                    foreach (var edge in edges)
                    {
                        if (edge.ResidualCapacity > 0 && distances[u] + edge.Cost < distances[edge.To])
                        {
                            distances[edge.To] = distances[u] + edge.Cost;
                            predecessors[edge.To] = edge;
                        }
                    }
                }
            }
        }

        return (predecessors, distances);
    }

    // Builds the flow network graph for task assignment.
    private void BuildGraph()
    {
        _nodeIds.Add(SourceId);
        _nodeIds.Add(SinkId);
        _nodeIds.AddRange(_data.Tasks.Select(t => t.Id));
        _nodeIds.AddRange(_data.Nodes.Select(n => n.Id));

        foreach (var nodeId in _nodeIds)
        {
            _graph[nodeId] = new List<Edge>();
        }

        // 1. Edges from Source to Tasks
        foreach (var task in _data.Tasks)
        {
            AddEdge(SourceId, task.Id, 1, 0);
        }

        // 2. Edges from Tasks to Nodes (only if resource-compatible)
        foreach (var task in _data.Tasks)
        {
            foreach (var node in _data.Nodes)
            {
                if (task.Cpu <= node.CpuCapacity && task.Ram <= node.RamCapacity &&
                    _data.ExecCost.TryGetValue(task.Id, out var nodeCosts) &&
                    nodeCosts.TryGetValue(node.Id, out var cost))
                {
                    AddEdge(task.Id, node.Id, 1, cost);
                }
            }
        }

        // 3. Edges from Nodes to Sink
        foreach (var node in _data.Nodes)
        {
            double minCpu = _data.Tasks.Where(t => t.Cpu > 0).Select(t => t.Cpu).DefaultIfEmpty(1).Min();
            double minRam = _data.Tasks.Where(t => t.Ram > 0).Select(t => t.Ram).DefaultIfEmpty(1).Min();
            int maxTasksByCpu = minCpu > 0 ? (int)(node.CpuCapacity / minCpu) : int.MaxValue;
            int maxTasksByRam = minRam > 0 ? (int)(node.RamCapacity / minRam) : int.MaxValue;

            int capacity = Math.Min(Math.Min(maxTasksByCpu, maxTasksByRam), _data.Tasks.Count);

            if (capacity > 0)
            {
                AddEdge(node.Id, SinkId, capacity, 0);
            }
        }
    }

    private void AddEdge(string from, string to, int capacity, double cost)
    {
        var forwardEdge = new Edge(from, to, capacity, cost);
        var reverseEdge = new Edge(to, from, 0, -cost);

        forwardEdge.ReverseEdge = reverseEdge;
        reverseEdge.ReverseEdge = forwardEdge;

        _graph[from].Add(forwardEdge);
        _graph[to].Add(reverseEdge);
    }

    // Topologically sorts tasks to respect dependencies.
    private List<string> GetTaskOrder()
    {
        var dependencyGraph = new Dictionary<string, List<string>>();
        var inDegree = new Dictionary<string, int>();

        foreach (var task in _data.Tasks)
        {
            dependencyGraph[task.Id] = new List<string>();
            inDegree[task.Id] = 0;
        }

        foreach (var dep in _data.Dependencies)
        {
            if (dependencyGraph.ContainsKey(dep.Before) && dependencyGraph.ContainsKey(dep.After))
            {
                dependencyGraph[dep.Before].Add(dep.After);
                inDegree[dep.After]++;
            }
        }

        var queue = new Queue<string>(inDegree.Where(d => d.Value == 0).Select(d => d.Key));
        var order = new List<string>();

        while (queue.Any())
        {
            var current = queue.Dequeue();
            order.Add(current);
            foreach (var neighbor in dependencyGraph[current])
            {
                inDegree[neighbor]--;
                if (inDegree[neighbor] == 0)
                {
                    queue.Enqueue(neighbor);
                }
            }
        }
        return order.Count == _data.Tasks.Count ? order : new List<string>();
    }

    // Schedules tasks on their assigned nodes, considering deadlines, dependencies, and time slots.
    private (Dictionary<string, ScheduleEntry> schedule, bool isValid) ScheduleTasks(Dictionary<string, string> assignments)
    {
        var schedule = new Dictionary<string, ScheduleEntry>();
        var taskOrder = GetTaskOrder();
        if (taskOrder.Count == 0) return (schedule, false); // Dependency cycle detected.

        var taskInfoDict = _data.Tasks.ToDictionary(t => t.Id, t => t);

        // Keep track of resource usage per node and time slot.
        var nodeTimeResources = _data.Nodes.ToDictionary(
            n => n.Id,
            n => _data.TimeSlots.ToDictionary(
                t => t,
                t => new { Cpu = 0.0, Ram = 0.0 }
            )
        );

        foreach (var taskId in taskOrder)
        {
            if (!assignments.ContainsKey(taskId)) continue; // Task not assigned, skip.

            var assignedNodeId = assignments[taskId];
            var taskInfo = taskInfoDict[taskId];
            var duration = _data.TaskDuration.GetValueOrDefault(taskId, 1);

            // Determine the earliest start time based on dependencies.
            double earliestStart = 0;
            foreach (var dep in _data.Dependencies)
            {
                if (dep.After == taskId && schedule.ContainsKey(dep.Before))
                {
                    var depFinishTime = schedule[dep.Before].StartTime + _data.TaskDuration.GetValueOrDefault(dep.Before, 1);
                    earliestStart = Math.Max(earliestStart, depFinishTime);
                }
            }

            bool taskScheduled = false;
            // Iterate through possible start times to find the first valid slot.
            foreach (var startTime in _data.TimeSlots.Where(t => t >= earliestStart))
            {
                if (startTime + duration > taskInfo.Deadline) continue;

                bool canSchedule = true;
                for (int t = startTime; t < startTime + duration; t++)
                {
                    if (!_data.TimeSlots.Contains(t))
                    {
                        canSchedule = false;
                        break;
                    }
                    var nodeCapacity = _data.NodeCapacityPerTime[assignedNodeId].GetValueOrDefault(t.ToString(), new Dictionary<string, double>());
                    if (nodeTimeResources[assignedNodeId][t].Cpu + taskInfo.Cpu > nodeCapacity.GetValueOrDefault("cpu", double.PositiveInfinity) ||
                        nodeTimeResources[assignedNodeId][t].Ram + taskInfo.Ram > nodeCapacity.GetValueOrDefault("ram", double.PositiveInfinity))
                    {
                        canSchedule = false;
                        break;
                    }
                }

                if (canSchedule)
                {
                    schedule[taskId] = new ScheduleEntry { Node = assignedNodeId, StartTime = startTime };
                    for (int t = startTime; t < startTime + duration; t++)
                    {
                        // Update resource usage for the time slots.
                        var currentUsage = nodeTimeResources[assignedNodeId][t];
                        nodeTimeResources[assignedNodeId][t] = new { Cpu = currentUsage.Cpu + taskInfo.Cpu, Ram = currentUsage.Ram + taskInfo.Ram };
                    }
                    taskScheduled = true;
                    break;
                }
            }

            if (!taskScheduled)
            {
                return (schedule, false); // Failed to find a valid schedule for this task.
            }
        }
        return (schedule, true);
    }
}

public class ProgramPhase2
{
    public static void Main(string[] args)
    {
        string jsonString = null;
        try
        {
            // Read all input from standard input until end-of-file is reached.
            jsonString = Console.In.ReadToEnd();
            if (string.IsNullOrWhiteSpace(jsonString))
            {
                PrintJsonError("Input JSON cannot be empty. Please provide input via standard input.");
                return;
            }

            var inputData = JsonSerializer.Deserialize<InputDataPhase2>(jsonString);

            string validationError = ValidateInput(inputData);
            if (validationError != null)
            {
                PrintJsonError(validationError);
                return;
            }

            var scheduler = new McmfScheduler(inputData);
            var result = scheduler.Solve();

            var options = new JsonSerializerOptions { WriteIndented = true };
            Console.WriteLine(JsonSerializer.Serialize(result, options));
        }
        catch (JsonException ex)
        {
            PrintJsonError($"Invalid JSON format: {ex.Message}");
        }
        catch (Exception ex)
        {
            PrintJsonError($"An unexpected error occurred: {ex.Message}");
        }
    }

    // Validates the input data to ensure all required fields are present and correctly formatted.
    private static string ValidateInput(InputDataPhase2 data)
    {
        if (data?.Tasks == null || data.Nodes == null || data.ExecCost == null || data.TimeSlots == null || data.NodeCapacityPerTime == null || data.Dependencies == null || data.TaskDuration == null)
        {
            return "Input must contain 'tasks', 'nodes', 'exec_cost', 'time_slots', 'node_capacity_per_time', 'dependencies', and 'task_duration'.";
        }

        var taskIds = data.Tasks.Select(t => t.Id).ToHashSet();
        var nodeIds = data.Nodes.Select(n => n.Id).ToHashSet();

        foreach (var task in data.Tasks)
        {
            if (string.IsNullOrEmpty(task.Id) || task.Cpu < 0 || task.Ram < 0 || task.Deadline < 0) return "Each task must have a valid 'id', 'cpu', 'ram', and 'deadline'.";
            if (!data.ExecCost.ContainsKey(task.Id)) return $"Execution cost for task '{task.Id}' is missing.";
            if (!data.TaskDuration.ContainsKey(task.Id) || data.TaskDuration[task.Id] < 0) return $"Duration for task '{task.Id}' is missing or invalid.";
        }

        foreach (var node in data.Nodes)
        {
            if (string.IsNullOrEmpty(node.Id) || node.CpuCapacity < 0 || node.RamCapacity < 0) return "Each node must have a valid 'id', 'cpu_capacity', and 'ram_capacity'.";
            if (!data.NodeCapacityPerTime.ContainsKey(node.Id)) return $"Node capacity per time for '{node.Id}' is missing.";
        }

        foreach (var dep in data.Dependencies)
        {
            if (string.IsNullOrEmpty(dep.Before) || string.IsNullOrEmpty(dep.After) || !taskIds.Contains(dep.Before) || !taskIds.Contains(dep.After)) return "Each dependency must have valid 'before' and 'after' task IDs.";
        }

        return null;
    }

    // Helper to print an error message in the expected JSON format and exit.
    private static void PrintJsonError(string message)
    {
        var errorResult = new { error = message };
        var options = new JsonSerializerOptions { WriteIndented = true };
        Console.WriteLine(JsonSerializer.Serialize(errorResult, options));
        Environment.Exit(1);
    }
}